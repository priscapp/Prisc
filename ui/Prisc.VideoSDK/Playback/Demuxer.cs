using System;
using System.Collections.Generic;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using Prisc.VideoSDK.Media;

namespace Prisc.VideoSDK.Playback
{
    /// <summary>
    /// The demux read-ahead rule, kept separate from the native plumbing so it can be tested.
    /// The demuxer reads until every stream is stocked, so no stream is ever left starved while
    /// the reader sleeps; <see cref="MaxBufferedBytes"/> is only a memory backstop for the case
    /// where one stream genuinely has no more packets to give (audio that ends before video),
    /// which would otherwise read the whole remaining file into memory.
    /// </summary>
    internal static class DemuxBudget
    {
        /// <summary>Packets each stream is read ahead to. ~0.4s of 60fps video, ~0.5s of AAC —
        /// enough that a consumer stall of a few frames does not restart the reader every packet.</summary>
        public const int MinPacketsPerStream = 24;

        /// <summary>Total queued payload that stops read-ahead regardless. Orders of magnitude
        /// above any real interleaving skew, so it never fires while a stream is still producing.</summary>
        public const long MaxBufferedBytes = 32L * 1024 * 1024;

        /// <param name="minPacketsAcrossStreams">The *least* stocked stream's packet count — the
        /// one that decides whether reading may stop.</param>
        public static bool ShouldPause(int minPacketsAcrossStreams, long totalBytes)
            => minPacketsAcrossStreams >= MinPacketsPerStream || totalBytes >= MaxBufferedBytes;
    }

    /// <summary>
    /// Owns the AVFormatContext and the single av_read_frame thread. One demux pass feeds every
    /// selected stream's <see cref="PacketQueue"/>; read-ahead is bounded across all streams at
    /// once by <see cref="DemuxBudget"/> rather than per queue. Seeks run on the demux thread:
    /// flush all queues (bumping their serials in lockstep), avformat keyframe-backward seek,
    /// resume reading.
    /// </summary>
    internal sealed unsafe class Demuxer : IDisposable
    {
        private AVFormatContext* _fmt;
        private AVPacket* _pkt;
        private Thread _thread;
        private readonly Dictionary<int, PacketQueue> _queues = new Dictionary<int, PacketQueue>();
        private PacketQueue[] _queueList = Array.Empty<PacketQueue>();
        private int[] _queueStreamIndexes = Array.Empty<int>();

        private readonly object _cmdSync = new object();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly ManualResetEventSlim _seekDone = new ManualResetEventSlim(false);
        private volatile bool _seekRequested;
        private long _seekTargetTicks;
        private int _serialAfterSeek;
        private volatile bool _running;
        private volatile bool _eofReached;
        private bool _disposed;

        public bool IsEof => _eofReached;

        /// <summary>One line of read-thread state for a failing test to print (diagnostic).</summary>
        internal string Describe()
            => $"demux(alive={_thread?.IsAlive}, running={_running}, seekRequested={_seekRequested}, eof={_eofReached})";

        public MediaInfo Open(string path)
        {
            FFmpegLoader.EnsureInitialized();

            AVFormatContext* fmt = null;
            int err = ffmpeg.avformat_open_input(&fmt, path, null, null);
            if (err < 0)
                throw new InvalidOperationException($"Failed to open '{path}': {FFmpegLoader.ErrorToString(err)}");

            err = ffmpeg.avformat_find_stream_info(fmt, null);
            if (err < 0)
            {
                ffmpeg.avformat_close_input(&fmt);
                throw new InvalidOperationException($"Failed to read stream info: {FFmpegLoader.ErrorToString(err)}");
            }

            _fmt = fmt;
            _pkt = ffmpeg.av_packet_alloc();
            return MediaProbe.BuildInfo(path, fmt);
        }

        public AVFormatContext* FormatContext => _fmt;

        public AVStream* GetStream(int index) => _fmt->streams[index];

        public void AttachQueue(int streamIndex, PacketQueue queue)
        {
            _queues[streamIndex] = queue;
            // a consumer running low resumes reading at once instead of at the next poll (see
            // PacketQueue.SetLowWater); half the read-ahead target leaves the reader that much
            // slack to refill before the consumer can catch up with it
            queue.SetLowWater(DemuxBudget.MinPacketsPerStream / 2, WakeReader);
            var list = new List<PacketQueue>(_queues.Values);
            var idx = new List<int>(_queues.Keys);
            _queueList = list.ToArray();
            _queueStreamIndexes = idx.ToArray();
        }

        public void Start()
        {
            _running = true;
            _thread = new Thread(ReadLoop) { Name = "prisc-demux", IsBackground = true };
            _thread.Start();
        }

        /// <summary>
        /// Synchronous seek executed on the demux thread: flushes every packet queue (serial++),
        /// seeks avformat backward to the nearest keyframe at/before target. Returns the new
        /// serial shared by all queues. Callable from any thread except the demux thread.
        /// </summary>
        public int SeekAndFlush(TimeSpan target)
        {
            lock (_cmdSync)
            {
                _seekDone.Reset();
                Interlocked.Exchange(ref _seekTargetTicks, target.Ticks);

                // Before the request, never after: the demux thread clears the interrupt as it
                // serves the seek, and one raised behind its back would stay up, every Put then
                // failing so the file is read to its end into nothing and the stream never
                // delivers another frame.
                var queues = _queueList;
                for (int i = 0; i < queues.Length; i++)
                    queues[i].SetProducerInterrupt(true);
                _seekRequested = true;
                _wake.Set();

                _seekDone.Wait();
                return _serialAfterSeek;
            }
        }

        private void ReadLoop()
        {
            bool eofSent = false;

            while (_running)
            {
                if (_seekRequested)
                {
                    DoSeek();
                    eofSent = false;
                    continue;
                }

                if (_eofReached)
                {
                    if (!eofSent)
                    {
                        var queues = _queueList;
                        for (int i = 0; i < queues.Length; i++)
                            queues[i].Put(null, eof: true);
                        eofSent = true;
                    }

                    // idle until a seek (or stop) wakes us.
                    _wake.WaitOne(100);
                    continue;
                }

                int ret = ffmpeg.av_read_frame(_fmt, _pkt);
                if (ret == ffmpeg.AVERROR_EOF)
                {
                    _eofReached = true;
                    continue;
                }

                if (ret < 0)
                {
                    // transient read error; avoid a hot spin.
                    Thread.Sleep(5);
                    continue;
                }

                if (_queues.TryGetValue(_pkt->stream_index, out var queue))
                {
                    if (!queue.Put(_pkt, eof: false))
                        ffmpeg.av_packet_unref(_pkt); // interrupted (seek/stop pending)
                }
                else
                {
                    ffmpeg.av_packet_unref(_pkt);
                }

                while (_running && !_seekRequested && ShouldPauseReading())
                    _wake.WaitOne(10);
            }
        }

        /// <summary>Whether read-ahead has gone far enough for now. Evaluated across every stream
        /// together, never per queue: obs recordings interleave badly enough that a second of
        /// video precedes the first audio packet, and parking on a full video queue while the
        /// audio queue is empty deadlocks the pipeline (the audio worker starves, the audio-master
        /// clock stops, the video presenter waits on it forever and never drains the video queue
        /// the demuxer is parked on).</summary>
        private bool ShouldPauseReading()
        {
            var queues = _queueList;
            if (queues.Length == 0)
                return false;

            int min = int.MaxValue;
            long bytes = 0;
            for (int i = 0; i < queues.Length; i++)
            {
                min = Math.Min(min, queues[i].Count);
                bytes += queues[i].Bytes;
            }

            return DemuxBudget.ShouldPause(min, bytes);
        }

        private void DoSeek()
        {
            var queues = _queueList;
            int newSerial = 0;
            for (int i = 0; i < queues.Length; i++)
            {
                newSerial = queues[i].Flush();
                queues[i].SetProducerInterrupt(false);
            }

            long targetTicks = Interlocked.Read(ref _seekTargetTicks);

            // Named explicitly, and in its own time base, rather than stream -1 and AV_TIME_BASE:
            // avformat rescales that to the nearest timestamp of this same stream, which rounds an
            // instant just before a keyframe onto the keyframe, past the target (see
            // TimeBase.TicksToStreamTimeFloor).
            int seekStream = ffmpeg.av_find_default_stream_index(_fmt);
            AVRational timeBase = seekStream >= 0 ? _fmt->streams[seekStream]->time_base : default;
            long ts;
            if (timeBase.num > 0 && timeBase.den > 0)
            {
                ts = TimeBase.TicksToStreamTimeFloor(targetTicks, timeBase.num, timeBase.den);
            }
            else
            {
                seekStream = -1;
                ts = TimeBase.Rescale(targetTicks, 1, TimeBase.TicksPerSecond, 1, ffmpeg.AV_TIME_BASE);
            }

            int err = ffmpeg.av_seek_frame(_fmt, seekStream, ts, ffmpeg.AVSEEK_FLAG_BACKWARD);
            if (err < 0)
            {
                // retry without backward flag (some containers reject it near 0/EOF).
                ffmpeg.av_seek_frame(_fmt, seekStream, ts, 0);
            }

            _eofReached = false;
            _serialAfterSeek = newSerial;
            _seekRequested = false;
            _seekDone.Set();
        }

        /// <summary>Ends the read loop's read-ahead pause early (any thread). A consumer can still
        /// be draining its queue after the demuxer is gone, so a disposed reader ignores it.</summary>
        private void WakeReader()
        {
            if (_disposed)
                return;
            try
            {
                _wake.Set();
            }
            catch (ObjectDisposedException)
            {
                // raced Dispose: nothing left to wake
            }
        }

        public void Stop()
        {
            _running = false;
            var queues = _queueList;
            for (int i = 0; i < queues.Length; i++)
                queues[i].SetProducerInterrupt(true);
            _wake.Set();

            // a stuck seek waiter would deadlock Stop; release it.
            if (_seekRequested)
            {
                _seekRequested = false;
                _seekDone.Set();
            }

            _thread?.Join(3000);
            _thread = null;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            Stop();

            if (_pkt != null)
            {
                var p = _pkt;
                ffmpeg.av_packet_free(&p);
                _pkt = null;
            }

            if (_fmt != null)
            {
                var f = _fmt;
                ffmpeg.avformat_close_input(&f);
                _fmt = null;
            }

            _wake.Dispose();
            _seekDone.Dispose();
        }
    }
}
