using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using Prisc.VideoSDK.Media;
using Prisc.VideoSDK.Playback;
using Xunit;
using H = Prisc.VideoSDK.Tests.HighFrameRatePlaybackTests;

namespace Prisc.VideoSDK.Tests
{
    /// <summary>
    /// Exact seeks through the real decoders with the GitHub #187 pre-roll savings on: the floor
    /// candidate held as its hardware surface and downloaded only when the seek lands, and the
    /// decoder told to skip the non-reference frames that cannot be the floor
    /// (<see cref="ExactSeekPreroll"/>). Whatever was skipped, every seek must land on the same
    /// frame a plain decode of every frame says is the floor — same pts and same picture. The
    /// fixture is variable-frame-rate with x264 B-frames, so plenty of floors are non-reference
    /// B-frames. Software always; D3D11VA/VideoToolbox where there is one (skips otherwise).
    /// </summary>
    public class ExactSeekDecodeTests : IClassFixture<HighFrameRateClips>, IDisposable
    {
        private const int W = 64, Hgt = 64, Frames = 150;
        private const long Second = TimeSpan.TicksPerSecond;

        /// <summary>Microseconds between frames, cycled: a VFR recording's irregular spacing.</summary>
        private static readonly int[] SpacingUs = { 8000, 33000, 17000, 50000, 21000, 12000, 40000 };

        private readonly HighFrameRateClips _clips;
        private readonly List<string> _tempFiles = new List<string>();

        public ExactSeekDecodeTests(HighFrameRateClips clips) => _clips = clips;

        public void Dispose()
        {
            foreach (var f in _tempFiles)
            {
                try { File.Delete(f); }
                catch { /* best effort */ }
            }
        }

        private static void RequireFFmpeg() =>
            Assert.SkipUnless(TestFFmpeg.Available, TestFFmpeg.SkipReason);

        /// <summary>Frame n's flat gray level: 37 apart from its neighbours, never repeated in
        /// the clip (37 and 200 are coprime), so the picture names its frame.</summary>
        private static byte Gray(int n) => (byte)(28 + n * 37 % 200);

        /// <summary>A video-only VFR clip: <see cref="Frames"/> flat gray frames on the
        /// microsecond time base, spaced by <see cref="SpacingUs"/>. Declared at 6 fps, so
        /// <see cref="Mp4Writer"/> keys every 60 frames (it keys every 10 s of the declared rate)
        /// — seeks late in a GOP have a long pre-roll.</summary>
        private string EncodeVfrFixture()
        {
            string path = Path.Combine(Path.GetTempPath(), $"prisc-exact-seek-vfr-{Guid.NewGuid():N}.mp4");
            _tempFiles.Add(path);
            using var writer = new Mp4Writer(path, new Mp4WriterOptions
            {
                Width = W, Height = Hgt, FpsNum = 6, FpsDen = 1, UseMicrosecondTimeBase = true,
            });

            var bgra = new byte[W * Hgt * 4];
            var pin = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            try
            {
                long us = 0;
                for (int n = 0; n < Frames; n++)
                {
                    for (int i = 0; i < bgra.Length; i += 4)
                    {
                        bgra[i] = bgra[i + 1] = bgra[i + 2] = Gray(n);
                        bgra[i + 3] = 0xFF;
                    }

                    writer.SubmitVideoFrame(pin.AddrOfPinnedObject(), W * 4, W, Hgt, us);
                    us += SpacingUs[n % SpacingUs.Length];
                }
            }
            finally
            {
                pin.Free();
            }

            writer.Finish();
            return path;
        }

        /// <summary>
        /// The pts (ticks, converted exactly as <see cref="VideoDecodeWorker"/> converts them) of
        /// every frame a plain software decode of <paramref name="path"/> puts out, in output
        /// order, with <c>skip_frame</c> = <paramref name="skip"/>. With
        /// <see cref="AVDiscard.AVDISCARD_NONREF"/> the frames missing from the result are the
        /// non-reference ones.
        /// </summary>
        internal static unsafe List<long> DecodeAllPts(string path, AVDiscard skip = AVDiscard.AVDISCARD_DEFAULT)
        {
            var result = new List<long>();
            AVFormatContext* fmt = null;
            AVCodecContext* ctx = null;
            AVPacket* pkt = ffmpeg.av_packet_alloc();
            AVFrame* frame = ffmpeg.av_frame_alloc();
            try
            {
                Assert.True(ffmpeg.avformat_open_input(&fmt, path, null, null) >= 0);
                Assert.True(ffmpeg.avformat_find_stream_info(fmt, null) >= 0);
                int si = ffmpeg.av_find_best_stream(fmt, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
                Assert.True(si >= 0);
                var st = fmt->streams[si];
                var codec = ffmpeg.avcodec_find_decoder(st->codecpar->codec_id);
                ctx = ffmpeg.avcodec_alloc_context3(codec);
                Assert.True(ffmpeg.avcodec_parameters_to_context(ctx, st->codecpar) >= 0);
                ctx->pkt_timebase = st->time_base;
                ctx->thread_count = 1;
                ctx->skip_frame = skip;
                Assert.True(ffmpeg.avcodec_open2(ctx, codec, null) >= 0);
                double tb = ffmpeg.av_q2d(st->time_base);

                while (ffmpeg.av_read_frame(fmt, pkt) >= 0)
                {
                    if (pkt->stream_index == si)
                    {
                        ffmpeg.avcodec_send_packet(ctx, pkt);
                        ReceiveAll(ctx, frame, tb, result);
                    }

                    ffmpeg.av_packet_unref(pkt);
                }

                ffmpeg.avcodec_send_packet(ctx, null);
                ReceiveAll(ctx, frame, tb, result);
                return result;
            }
            finally
            {
                ffmpeg.av_frame_free(&frame);
                ffmpeg.av_packet_free(&pkt);
                if (ctx != null)
                    ffmpeg.avcodec_free_context(&ctx);
                if (fmt != null)
                    ffmpeg.avformat_close_input(&fmt);
            }
        }

        /// <summary>
        /// The [dts, pts) tick windows of the stream's key packets. A target inside one is a
        /// known limit of the seek itself, not of the pre-roll: the MP4 demuxer seeks by decode
        /// timestamp, so a target after a keyframe's dts but before its pts (with B-frames a
        /// keyframe decodes a few frames before it displays) starts decoding at that keyframe,
        /// nothing at or before the target is ever decoded, and the seek shows the keyframe —
        /// with or without the pre-roll skip (checked by disabling it).
        /// </summary>
        internal static unsafe List<(long Dts, long Pts)> KeyframeDecodeWindows(string path)
        {
            var windows = new List<(long, long)>();
            AVFormatContext* fmt = null;
            AVPacket* pkt = ffmpeg.av_packet_alloc();
            try
            {
                Assert.True(ffmpeg.avformat_open_input(&fmt, path, null, null) >= 0);
                Assert.True(ffmpeg.avformat_find_stream_info(fmt, null) >= 0);
                int si = ffmpeg.av_find_best_stream(fmt, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
                double tb = ffmpeg.av_q2d(fmt->streams[si]->time_base);
                while (ffmpeg.av_read_frame(fmt, pkt) >= 0)
                {
                    if (pkt->stream_index == si && (pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0
                        && pkt->pts != ffmpeg.AV_NOPTS_VALUE && pkt->dts != ffmpeg.AV_NOPTS_VALUE)
                    {
                        windows.Add(((long)(pkt->dts * tb * TimeSpan.TicksPerSecond), (long)(pkt->pts * tb * TimeSpan.TicksPerSecond)));
                    }

                    ffmpeg.av_packet_unref(pkt);
                }

                return windows;
            }
            finally
            {
                ffmpeg.av_packet_free(&pkt);
                if (fmt != null)
                    ffmpeg.avformat_close_input(&fmt);
            }
        }

        private static bool InKeyframeDecodeWindow(List<(long Dts, long Pts)> windows, long target)
            => windows.Any(w => target >= w.Dts && target < w.Pts);

        private static unsafe void ReceiveAll(AVCodecContext* ctx, AVFrame* frame, double timeBase, List<long> into)
        {
            while (ffmpeg.avcodec_receive_frame(ctx, frame) == 0)
            {
                long ts = frame->best_effort_timestamp;
                if (ts != ffmpeg.AV_NOPTS_VALUE)
                    into.Add((long)(ts * timeBase * TimeSpan.TicksPerSecond));
                ffmpeg.av_frame_unref(frame);
            }
        }

        /// <summary>Records the last picture handed to it: its pts and its centre pixel.</summary>
        private sealed class ProbeSink : IFrameSink, IDisposable
        {
            private readonly object _sync = new object();
            private IntPtr _buf;
            private int _bufBytes;

            public long LastPts { get; private set; } = long.MinValue;
            public byte LastGray { get; private set; }

            public FrameTarget BeginFrame(int width, int height)
            {
                lock (_sync)
                {
                    int bytes = width * 4 * height;
                    if (_bufBytes < bytes)
                    {
                        if (_buf != IntPtr.Zero)
                            Marshal.FreeHGlobal(_buf);
                        _buf = Marshal.AllocHGlobal(bytes);
                        _bufBytes = bytes;
                    }

                    return new FrameTarget(_buf, width * 4, width, height, null);
                }
            }

            public void CompleteFrame(in FrameTarget target, TimeSpan pts)
            {
                lock (_sync)
                {
                    LastGray = Marshal.ReadByte(target.Address, target.RowBytes * (target.Height / 2) + target.Width / 2 * 4);
                    LastPts = pts.Ticks;
                }
            }

            public void Dispose()
            {
                lock (_sync)
                {
                    if (_buf != IntPtr.Zero)
                        Marshal.FreeHGlobal(_buf);
                    _buf = IntPtr.Zero;
                }
            }
        }

        private static long Floor(IReadOnlyList<long> sortedPts, long target)
        {
            long floor = long.MinValue;
            foreach (long p in sortedPts)
            {
                if (p > target)
                    break;
                floor = p;
            }

            return floor;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Exact_seeks_land_on_the_floor_frame_of_a_plain_decode(bool hardware)
        {
            RequireFFmpeg();

            string path = EncodeVfrFixture();
            var all = DecodeAllPts(path).OrderBy(p => p).ToList();
            Assert.Equal(Frames, all.Count);
            var reference = new HashSet<long>(DecodeAllPts(path, AVDiscard.AVDISCARD_NONREF));
            Assert.True(all.Count - reference.Count >= Frames / 5,
                $"the fixture has only {all.Count - reference.Count} non-reference frames — not the B-frame stream this test needs");

            // every frame of the second and third GOP as a target, and the instant just before the
            // next frame: the floor of both is that frame. Roughly half of them are non-reference.
            // (outside the demuxer's keyframe dts→pts windows, see KeyframeDecodeWindows)
            var windows = KeyframeDecodeWindows(path);
            var targets = new List<long>();
            for (int n = 60; n < Frames - 1; n += 2)
            {
                targets.Add(all[n]);
                targets.Add(all[n + 1] - 1);
            }

            targets.RemoveAll(t => InKeyframeDecodeWindow(windows, t));
            Assert.True(targets.Count >= 60, $"only {targets.Count} targets clear of keyframe windows");

            var demuxer = new Demuxer();
            var queue = new PacketQueue(32);
            var sink = new ProbeSink();
            var landed = new BlockingCollection<long>();
            long commits = 0;
            VideoDecodeWorker worker = null;
            try
            {
                var info = demuxer.Open(path);
                int streamIndex = info.VideoStreams[0].StreamIndex;
                demuxer.AttachQueue(streamIndex, queue);
                worker = new VideoDecodeWorker(
                    demuxer, streamIndex, queue,
                    new VideoOpenOptions { EnableHardwareDecode = hardware },
                    new PlaybackClock(),
                    () => sink,
                    () => false, // paused: the seek's immediate frame is what presents
                    (w, pts) => landed.Add(pts.Ticks));
                worker.FrameProbe = (presented, _) =>
                {
                    if (!presented)
                        Interlocked.Increment(ref commits);
                };

                worker.PrepareSeek(TimeSpan.Zero, SeekMode.Exact);
                worker.OnSeeked(0);
                demuxer.Start();
                worker.Start();
                Assert.True(landed.TryTake(out _, 10000), "the opening frame never presented");
                Assert.SkipWhen(hardware && !worker.IsHardware, "D3D11VA/VideoToolbox decoding is not available here");

                int nonRefFloors = 0;
                foreach (long target in targets)
                {
                    worker.PrepareSeek(new TimeSpan(target), SeekMode.Exact);
                    worker.OnSeeked(demuxer.SeekAndFlush(new TimeSpan(target)));
                    Assert.True(landed.TryTake(out long pts, 10000), $"the seek to {target} never landed");

                    long floor = Floor(all, target);
                    Assert.True(pts == floor, $"the seek to {target} landed on {pts}, the floor is {floor}");
                    int n = all.IndexOf(floor);
                    Assert.True(Math.Abs(sink.LastGray - Gray(n)) <= 10,
                        $"the seek to {target} showed gray {sink.LastGray}, frame {n} is {Gray(n)}");
                    if (!reference.Contains(floor))
                        nonRefFloors++;
                }

                Assert.True(nonRefFloors >= 10, $"only {nonRefFloors} seeks landed on a non-reference frame");
                Assert.True(worker.PrerollDominatedPackets > 0, "no pre-roll packet was ever skippable — the rule never ran");
                if (hardware)
                {
                    Assert.True(worker.IsHardware, "the decoder fell back to software during the seeks");

                    // every landing downloads, but into the slots' own buffers: one allocation
                    // per frame-queue slot at most, for the whole run
                    Assert.InRange(worker.DownloadBufferAllocations, 1, 4);

                    // and only the frames that reach the queue are downloaded — each seek's
                    // landing and the paused queue behind it — never the floor candidates a seek
                    // passes over (up to a GOP each, held as GPU surfaces). Counted with the
                    // threads stopped, so no download is in flight
                    demuxer.Stop();
                    queue.Stop();
                    worker.Dispose();
                    Assert.Equal(Interlocked.Read(ref commits), worker.DownloadsTotal);
                    Assert.True(worker.DownloadsTotal < targets.Count * 5,
                        $"{worker.DownloadsTotal} downloads for {targets.Count} seeks");
                }
            }
            finally
            {
                demuxer.Stop();
                queue.Stop();
                worker?.Dispose();
                queue.Dispose();
                demuxer.Dispose();
                sink.Dispose();
                landed.Dispose();
            }
        }

        /// <summary>
        /// Hardware only: a long session of playback, scrubbing and exact seeks keeps decoding on
        /// the GPU, and every exact seek lands on its floor frame. An exact seek holds its floor
        /// candidate's surface outside the decoder's fixed D3D11VA surface pool while it decodes
        /// on; were the pool to run dry, every frame would fail and the worker would drop to
        /// software for good — silently, at several times the CPU. A regression test for that
        /// whole path, not proof of <c>extra_hw_frames</c>: FFmpeg's own pool already has room
        /// for the held surface (see <c>VideoDecodeWorker.OpenDecoder</c>), and this passes with
        /// the margin set to 0 as well.
        /// </summary>
        [Fact]
        public async Task Hardware_decoding_survives_long_playback_and_many_seeks()
        {
            RequireFFmpeg();

            const int fps = 60, seconds = 4;
            string path = _clips.ShortGopClip(fps, seconds, 30);
            var all = DecodeAllPts(path).OrderBy(p => p).ToList();
            var windows = KeyframeDecodeWindows(path);
            var (project, _, _) = H.ClipProject(path, fps, seconds);
            var events = new ConcurrentQueue<CompositionPlayer.PipeFrameEvent>();
            using var player = new CompositionPlayer { FrameProbe = events.Enqueue };
            await player.OpenAsync(project, new VideoOpenOptions { EnableHardwareDecode = true, MaxPresentFps = 60 });
            Assert.True(H.WaitUntil(() => events.Any(e => e.Presented), 10000), "no first frame after open");

            bool? Hardware() => player.GetStatistics().Video.FirstOrDefault()?.IsHardware;
            Assert.SkipWhen(Hardware() != true, "D3D11VA/VideoToolbox decoding is not available here");

            var rng = new Random(187);
            long duration = seconds * Second;
            for (int round = 0; round < 4; round++)
            {
                // play a stretch (to the end, on the last round)
                await player.SeekAsync(new TimeSpan(round * duration / 5), SeekMode.Exact);
                long stopAt = round == 3 ? long.MaxValue : (round + 1) * duration / 5 + Second / 2;
                player.Play();
                Assert.True(H.WaitUntil(() => player.State == PlayerState.Ended || player.Position.Ticks >= stopAt, 15000),
                    $"playback stalled: {player.DescribeTransport()}");
                player.Pause();
                Assert.True(Hardware() == true, $"fell back to software during playback round {round}");

                for (int i = 0; i < 20; i++)
                {
                    // a burst of scrub seeks, not waited for, then the release's exact seek
                    for (int k = 0; k < 4; k++)
                        _ = player.SeekAsync(new TimeSpan((long)(rng.NextDouble() * duration)), SeekMode.Fast);

                    long target;
                    do
                        target = (long)(rng.NextDouble() * (duration - Second / fps));
                    while (InKeyframeDecodeWindow(windows, target));
                    long floor = Floor(all, target);
                    long since = Stopwatch.GetTimestamp();
                    await player.SeekAsync(new TimeSpan(target), SeekMode.Exact);
                    long? Up() => events.Where(e => e.Presented && !e.Mask && e.Stamp > since)
                        .Select(e => (long?)e.PtsTicks).LastOrDefault();
                    Assert.True(H.WaitUntil(() => Up() == floor, 10000),
                        $"round {round}, exact seek {i} to {target}: expected {floor}, the picture up is {Up()}");
                }

                Assert.True(Hardware() == true, $"fell back to software during the seeks of round {round}");
            }
        }

        /// <summary>
        /// Hardware only: a device that keeps decoding but can no longer download (a staging
        /// texture that will not map, say) must fall back to software like a decoder that fails
        /// outright. Each downloaded frame used to reset the error count first — it decoded fine —
        /// so the count never got past one, every frame was cancelled, and the preview froze for
        /// good with no fallback.
        /// </summary>
        [Fact]
        public void Repeated_download_failures_fall_back_to_software()
        {
            RequireFFmpeg();

            string path = _clips.ShortGopClip(60, 4, 30);
            var demuxer = new Demuxer();
            var queue = new PacketQueue(32);
            var sink = new ProbeSink();
            var landed = new BlockingCollection<long>();
            VideoDecodeWorker worker = null;
            try
            {
                var info = demuxer.Open(path);
                int streamIndex = info.VideoStreams[0].StreamIndex;
                demuxer.AttachQueue(streamIndex, queue);
                worker = new VideoDecodeWorker(
                    demuxer, streamIndex, queue,
                    new VideoOpenOptions { EnableHardwareDecode = true },
                    new PlaybackClock(), () => sink, () => false,
                    (w, pts) => landed.Add(pts.Ticks));
                Assert.SkipUnless(worker.IsHardware, "D3D11VA/VideoToolbox decoding is not available here");

                worker.SimulateDownloadFailure = true;
                worker.PrepareSeek(TimeSpan.Zero, SeekMode.Fast);
                worker.OnSeeked(0);
                demuxer.Start();
                worker.Start();

                // the fallback decoder resumes at the next keyframe; its frame is the landing
                Assert.True(landed.TryTake(out long pts, 10000), "nothing was ever presented: no fallback");
                Assert.False(worker.IsHardware, "presented without falling back?");
                Assert.True(sink.LastPts == pts);
            }
            finally
            {
                demuxer.Stop();
                queue.Stop();
                worker?.Dispose();
                queue.Dispose();
                demuxer.Dispose();
                sink.Dispose();
                landed.Dispose();
            }
        }
    }
}
