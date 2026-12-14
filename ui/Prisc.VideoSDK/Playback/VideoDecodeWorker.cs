using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;

namespace Prisc.VideoSDK.Playback
{
    /// <summary>
    /// Decode + present pipeline for one video track.
    ///
    /// Decode thread: packets → avcodec (the platform's hardware decoder first — D3D11VA on
    /// Windows, VideoToolbox on macOS — with automatic software fallback) → presentation-slot
    /// decimation while playing (<see cref="PresentDecimator"/>: at most
    /// <see cref="VideoOpenOptions.MaxPresentFps"/> frames per wall second survive, decided from
    /// the pts alone, before anything is paid for the frame) → GPU→CPU download for hw frames →
    /// bounded <see cref="FrameQueue"/> (decode-ahead ~4). While playing, a parent pipe's
    /// <see cref="DecodeGovernor"/> also decides per packet how much the decoder decodes at all
    /// (skip non-reference frames, or keyframes only) when the source rate the playhead demands
    /// outruns what decimation can show, or the decoder falls behind the clock; whenever the
    /// decoder is left without references (a skim, a software fallback), non-key packets stay
    /// out of it until the next keyframe (<see cref="_needKey"/>). A hardware frame
    /// that survives is downloaded straight into its queue slot's persistent CPU buffer
    /// (<see cref="FrameQueue.PooledDownloadTarget"/>). An exact seek decodes forward from the
    /// keyframe holding only the GPU surface of its floor candidate, downloads just the frame it
    /// lands on, and lets the decoder skip the non-reference frames that cannot be that frame
    /// (<see cref="ExactSeekPreroll"/>).
    /// Present thread: takes frames in pts order, paces against the shared
    /// <see cref="PlaybackClock"/> in wall time (<see cref="PresentPacing"/>), drops a late frame
    /// only when a newer due one is queued behind it, and sws_scales BGRA *directly into the
    /// sink's locked target* at presented size (<see cref="VideoOpenOptions.MaxPresentHeight"/>).
    /// Steady-state managed allocation is zero: AVPacket/AVFrame/SwsContext and the pointer
    /// arrays are all reused.
    /// </summary>
    internal sealed unsafe class VideoDecodeWorker : IDisposable
    {
        private readonly Demuxer _demuxer;
        private readonly int _streamIndex;
        private readonly PacketQueue _packets;
        private readonly FrameQueue _frames;
        private readonly VideoOpenOptions _options;
        private readonly PlaybackClock _clock;
        private readonly Func<IFrameSink> _sinkAccessor;
        private readonly Func<bool> _isPlaying;
        /// <summary>Invoked (decode-side threads) when a seek's immediate frame was presented.</summary>
        private readonly Action<VideoDecodeWorker, TimeSpan> _immediatePresented;
        /// <summary>Optional map from source pts ticks to the clock's time domain, used only for
        /// pacing decisions: the present thread's present/drop timing, and the decode thread's
        /// presentation-slot decimation (<see cref="PresentDecimator"/>) and load governing
        /// (<see cref="DecodeGovernor"/>). Null = identity (the clock runs in source time, as in
        /// <see cref="FFmpegVideoPlayer"/>). <c>CompositionPlayer</c> passes its timeline mapping
        /// here so one shared clock in output-timeline time paces every stream. Frames are still
        /// committed/presented with their source pts. Called on BOTH the decode and the present
        /// thread, once per frame each, and on the decode thread once or twice more per packet
        /// while a governed pipe plays (the packet's keyframe instant, the next keyframe's latest
        /// instant); must be cheap and thread-safe.</summary>
        private readonly Func<long, long> _sourceToClock;

        /// <summary>Decode thread only: the load governor (GitHub #187), or null for a pipe that
        /// must decode every frame decimation keeps — a person-matte pipe, which has to keep the
        /// same frames as its parent whatever either one's load (see
        /// <c>CompositionPlayer.BuildMattePipe</c>).</summary>
        private readonly DecodeGovernor _governor;

        /// <summary>The keyframes the container's index lists (see <see cref="IndexKeyTimestamps"/>),
        /// for a governed pipe; empty otherwise. Immutable.</summary>
        private readonly long[] _indexKeys = Array.Empty<long>();

        /// <summary>Optional: source ticks per clock tick at the playhead as the owner knows it
        /// (clip speed × speed items; NaN = unknown). Caps the governor's estimate of the playing
        /// speed. Decode thread; must be cheap and thread-safe.</summary>
        private readonly Func<double> _sourceSlopeAtPlayhead;

        private AVCodecContext* _ctx;
        private AVCodec* _codec;
        private AVBufferRef* _hwDeviceRef;
        private AVFrame* _decFrame;

        /// <summary>The newest at-or-before-target frame during an exact seek, as the decoder put
        /// it out: for hardware decoding that is a reference to the GPU surface itself, so the
        /// candidates the seek passes over are never downloaded — only the one it lands on, in
        /// <see cref="CommitHeldSeekFrame"/>. Holding a surface keeps it out of the decoder's
        /// fixed D3D11VA pool, which <c>extra_hw_frames</c> leaves margin for (see
        /// <see cref="OpenDecoder"/>).</summary>
        private AVFrame* _heldSeekFrame;
        private long _heldSeekTicks = long.MinValue;
        private AVPacket* _pkt;
        private SwsContext* _sws;
        private AVCodecContext_get_format _getFormatDelegate; // rooted for the codec's lifetime
        private bool _isHw;
        private int _consecutiveErrors;

        /// <summary>Decode thread only: hardware downloads that failed in a row. Counted apart from
        /// <see cref="_consecutiveErrors"/>, which every successfully decoded frame resets — a
        /// download fails only after its frame decoded, so a device that decodes but can no longer
        /// transfer (a failed staging-texture map) never reached the software fallback, and every
        /// frame was cancelled: a preview frozen for good.</summary>
        private int _consecutiveDownloadErrors;
        private const int FallbackErrorCount = 10;

        /// <summary>
        /// Decode thread only: the decoder holds no usable references, so a non-key packet sent
        /// now would decode against missing pictures — garbage, silently (FFmpeg reports no error
        /// for a P-frame whose reference was never decoded), or nothing at all after a flush —
        /// and every non-key packet is dropped unsent until a key packet goes in. Set by the
        /// keyframe skim (it drops non-key packets and flushes after each keyframe) and by the
        /// in-place software fallback (a fresh decoder); cleared by a new serial (a seek starts
        /// at a keyframe) and by sending a key packet. The skim's own tier ends only at a key, but
        /// the governor can be suspended mid-skim — a plain pause, the playhead entering a gap —
        /// and the packets after that point used to go straight in.
        /// </summary>
        private bool _needKey;

        /// <summary>Decode thread only: whether hardware frames download into the frame queue's
        /// per-slot buffers (<see cref="FrameQueue.PooledDownloadTarget"/>). Cleared for good the
        /// first time a pooled transfer fails where a plain one succeeds — a platform whose
        /// transfer will not write into a caller's buffer — so the worker then downloads into
        /// fresh memory per frame, as it always used to. A failed buffer allocation or ref does
        /// not clear it: that says nothing about the platform.</summary>
        private bool _pooledDownload = true;

        /// <summary>Decode thread only: which packets of an exact seek's pre-roll cannot hold its
        /// floor frame and may be skipped if non-reference.</summary>
        private readonly ExactSeekPreroll _seekPreroll = new ExactSeekPreroll();
        private long _prerollDominatedCount; // packets sent under skip_frame=NONREF as dominated

        /// <summary>Test/diagnostic: <see cref="Download"/> fails every transfer (as a device that
        /// decodes but can no longer map its staging textures would).</summary>
        internal bool SimulateDownloadFailure { get; set; }

        // reused pointer arrays for sws_scale (no per-frame allocation)
        private readonly byte*[] _srcData = new byte*[4];
        private readonly int[] _srcStride = new int[4];
        private readonly byte*[] _dstData = new byte*[4];
        private readonly int[] _dstStride = new int[4];

        private Thread _decodeThread;
        private Thread _presentThread;
        private volatile bool _running;
        private readonly ManualResetEventSlim _presentWake = new ManualResetEventSlim(false);

        // seek/serial state
        private int _decodeSerial = -1;              // decode thread only
        private int _activeSerial = -1;              // published to present thread
        private long _exactDiscardTicks = long.MinValue; // decode thread; loaded on serial adoption
        private long _pendingSeekTargetTicks = long.MinValue;
        private int _pendingSeekExact;               // 1 = exact
        private int _presentImmediateOnce;           // 0 = none; else the token of the seek requesting it
        private int _immediateRequestId;             // token source for _presentImmediateOnce (never reused)
        private int _immediateMinSerial;             // guards immediate-present against stale frames
        private int _stepOnce;
        private TaskCompletionSource _stepTcs;
        private Action<TimeSpan> _stepPresented;
        private volatile bool _eofPresented;

        // timing/stats (Interlocked)
        private long _decodeTicks, _transferTicks, _convertTicks;
        private long _decodedCount, _presentedCount, _droppedTotal;
        private long _statsStampTicks;
        private long _downloadedCount, _decimatedCount;
        private long _downloadsTotal;    // cumulative, for tests
        private long _keySkippedCount;   // packets the keyframes-only tier dropped unsent
        private int _governorTierMax;    // highest tier applied since the last statistics read
        private long _lastPtsTicks = long.MinValue;
        private readonly long _frameDurTicks;

        /// <summary>A frame later than this (wall time) may be dropped — if a newer one is due
        /// behind it (see <see cref="PresentPacing"/>).</summary>
        private readonly long _lateThresholdWallTicks;

        /// <summary>Decode thread only: thins playing frames to one per presentation slot.</summary>
        private readonly PresentDecimator _decimator;

        /// <summary>The serial whose frames some decode-side discard has thinned, so its queued
        /// frames are not consecutive source frames; see <see cref="QueueSparse"/>. Every discard
        /// sets it: presentation-slot decimation (<see cref="ReceiveFrames"/>), a governor tier
        /// above full decoding (<see cref="GovernPacket"/> — non-reference skipping is invisible
        /// from here, so any packet sent under it counts), and a non-key packet dropped unsent by
        /// the keyframe skim or the <see cref="_needKey"/> latch. Tagged with the serial rather
        /// than a flag so a seek clears it by changing the active serial — no reset can race the
        /// decode thread still finishing a pre-seek frame.</summary>
        private int _sparseSerial = int.MinValue;
        private readonly AVRational _timeBase;
        private bool _disposed;

        public VideoDecodeWorker(
            Demuxer demuxer, int streamIndex, PacketQueue packets, VideoOpenOptions options,
            PlaybackClock clock, Func<IFrameSink> sinkAccessor, Func<bool> isPlaying,
            Action<VideoDecodeWorker, TimeSpan> immediatePresented,
            Func<long, long> sourceToClockTicks = null,
            DecodeGovernorSettings governor = null,
            Func<double> sourceSlopeAtPlayhead = null)
        {
            _demuxer = demuxer;
            _streamIndex = streamIndex;
            _packets = packets;
            _options = options;
            _clock = clock;
            _sinkAccessor = sinkAccessor;
            _isPlaying = isPlaying;
            _immediatePresented = immediatePresented;
            _sourceToClock = sourceToClockTicks;
            _frames = new FrameQueue(4);

            var st = demuxer.GetStream(streamIndex);
            _timeBase = st->time_base;

            double fps = st->avg_frame_rate.den != 0 ? ffmpeg.av_q2d(st->avg_frame_rate) : 0;
            if (fps <= 0 && st->r_frame_rate.den != 0)
                fps = ffmpeg.av_q2d(st->r_frame_rate);
            if (fps <= 0)
                fps = 30;
            _frameDurTicks = (long)(TimeSpan.TicksPerSecond / fps);

            // the host's refresh rate as the grid it means: Windows truncates 59.94 Hz to 59, and
            // a 59-slot grid drops one frame a second from a 60 fps recording at 1x
            double grid = PresentDecimator.GridFps(options.MaxPresentFps);
            _decimator = new PresentDecimator(grid);
            _lateThresholdWallTicks = PresentPacing.LateThresholdWallTicks(grid);
            if (governor != null)
            {
                _governor = new DecodeGovernor(governor, fps, grid);
                // read here, before the owner starts the demux thread: a demuxer that indexes
                // as it reads (Matroska without cues) may grow the index under a reader
                _governor.SeedKeyInterval(IndexKeyIntervalTicks(st, _timeBase));
                _indexKeys = IndexKeyTimestamps(st);
            }

            _sourceSlopeAtPlayhead = sourceSlopeAtPlayhead;

            try
            {
                OpenDecoder(tryHardware: options.EnableHardwareDecode);
            }
            catch
            {
                // OpenDecoder can throw after avcodec_alloc_context3 succeeded (parameters_to_
                // context / avcodec_open2); the caller never sees this instance, so free the
                // partial native state here or it leaks for the process lifetime.
                Dispose();
                throw;
            }

            _decFrame = ffmpeg.av_frame_alloc();
            _heldSeekFrame = ffmpeg.av_frame_alloc();
            _pkt = ffmpeg.av_packet_alloc();
            _statsStampTicks = Stopwatch.GetTimestamp();
        }

        /// <summary>How many index entries <see cref="IndexKeyIntervalTicks"/> reads at most: a
        /// few dozen GOPs of a 240 fps recording, a few milliseconds at open, whatever the length
        /// of the file (an hour of it indexes close to a million frames).</summary>
        private const int MaxIndexEntriesScanned = 1 << 14;

        /// <summary>How many key intervals <see cref="IndexKeyIntervalTicks"/> takes the longest of
        /// — the same reading as the governor's own window of observed intervals, longer so one
        /// scene-cut keyframe cannot hide a long GOP.</summary>
        private const int IndexKeyIntervals = 8;

        /// <summary>
        /// The longest interval between the first few keyframes the container's index lists for
        /// <paramref name="st"/> (source ticks), or MinValue when it lists fewer than two — no
        /// index (MPEG-TS, raw streams), or a stream with one keyframe. MP4 builds the whole index
        /// from its sync-sample table at open, Matroska from its cues. The entries carry decode
        /// timestamps, but the interval between two keyframes is the same in either clock. Must
        /// not race the demux thread (see the caller).
        /// </summary>
        internal static long IndexKeyIntervalTicks(AVStream* st, AVRational timeBase)
        {
            int count = Math.Min(ffmpeg.avformat_index_get_entries_count(st), MaxIndexEntriesScanned);
            long prev = long.MinValue, longest = long.MinValue;
            int intervals = 0;
            for (int i = 0; i < count && intervals < IndexKeyIntervals; i++)
            {
                var e = ffmpeg.avformat_index_get_entry(st, i);
                // flags:2 then size:30 — the flags are the low two bits
                if (e == null || (e->flags2_size30 & ffmpeg.AVINDEX_KEYFRAME) == 0 || e->timestamp == ffmpeg.AV_NOPTS_VALUE)
                    continue;
                long ticks = (long)(e->timestamp * ffmpeg.av_q2d(timeBase) * TimeSpan.TicksPerSecond);
                if (prev != long.MinValue && ticks > prev)
                {
                    longest = Math.Max(longest, ticks - prev);
                    intervals++;
                }

                prev = ticks;
            }

            return longest;
        }

        /// <summary>How many index entries <see cref="IndexKeyTimestamps"/> reads at most: over an
        /// hour of a 240 fps recording, about ten milliseconds at open (10 ns an entry, measured).
        /// Keyframes past that are simply not known (no GOP-tail cut there).</summary>
        private const int MaxIndexKeyEntriesScanned = 1 << 20;

        /// <summary>
        /// The timestamps (stream time base, ascending) of the keyframes the container's index
        /// lists for <paramref name="st"/> — empty without an index. This is what tells the
        /// governor where the next keyframe IS (see <see cref="NextIndexKeySourceTicks"/>), which
        /// the key interval can only guess at: a stream keyed on scene cuts has GOPs of any
        /// length. A copy, taken before the demux thread starts (see the caller): the index of a
        /// file read front to back with no cues or of a fragmented MP4 grows as it is read, and
        /// those later keyframes stay unknown here.
        /// </summary>
        internal static long[] IndexKeyTimestamps(AVStream* st)
        {
            int count = Math.Min(ffmpeg.avformat_index_get_entries_count(st), MaxIndexKeyEntriesScanned);
            var keys = new List<long>();
            long prev = long.MinValue;
            for (int i = 0; i < count; i++)
            {
                var e = ffmpeg.avformat_index_get_entry(st, i);
                // flags:2 then size:30 — the flags are the low two bits
                if (e == null || (e->flags2_size30 & ffmpeg.AVINDEX_KEYFRAME) == 0
                    || e->timestamp == ffmpeg.AV_NOPTS_VALUE || e->timestamp <= prev)
                    continue;
                keys.Add(prev = e->timestamp);
            }

            return keys.ToArray();
        }

        /// <summary>
        /// The source instant of the keyframe after the key packet in <see cref="_pkt"/>, when the
        /// container's index lists both (MinValue otherwise: no index, the last keyframe, one the
        /// index does not carry). The index is in decode timestamps where the container has them
        /// (MP4) and presentation ones where it does not (Matroska's cues), so the packet is
        /// looked up by either; the distance to the next entry is the same in both clocks. An
        /// index that lists only some keyframes names a later one than the next, which errs on
        /// the side of cutting late. Decode thread only.
        /// </summary>
        private long NextIndexKeySourceTicks()
        {
            long src = PacketSourceTicks();
            if (_indexKeys.Length < 2 || src == long.MinValue)
                return long.MinValue;

            int i = _pkt->dts != ffmpeg.AV_NOPTS_VALUE ? Array.BinarySearch(_indexKeys, _pkt->dts) : -1;
            if (i < 0 && _pkt->pts != ffmpeg.AV_NOPTS_VALUE)
                i = Array.BinarySearch(_indexKeys, _pkt->pts);
            if (i < 0 || i + 1 >= _indexKeys.Length)
                return long.MinValue;
            return src + StreamToTicks(_indexKeys[i + 1] - _indexKeys[i]);
        }

        public int StreamIndex => _streamIndex;
        public bool IsHardware => _isHw;

        /// <summary>Whether the last seek's frame (see <see cref="PrepareSeek"/>) has yet to be
        /// presented. Any thread.</summary>
        public bool ImmediatePending => Volatile.Read(ref _presentImmediateOnce) != 0;
        public bool EofPresented => _eofPresented;
        public int SourceWidth { get; private set; }
        public int SourceHeight { get; private set; }
        public TimeSpan FrameDuration => new TimeSpan(_frameDurTicks);

        /// <summary>Test/diagnostic: packets an exact seek's pre-roll sent with non-reference
        /// skipping on, because they could not hold the floor frame (see
        /// <see cref="ExactSeekPreroll"/>). Cumulative.</summary>
        internal long PrerollDominatedPackets => Interlocked.Read(ref _prerollDominatedCount);

        /// <summary>Test/diagnostic: download-buffer (re)allocations of this worker's frame queue
        /// (see <see cref="FrameQueue.PoolAllocations"/>). Cumulative.</summary>
        internal long DownloadBufferAllocations => _frames.PoolAllocations;

        /// <summary>Test/diagnostic: GPU→CPU downloads this worker has made. Cumulative. Every
        /// download is of a frame about to be committed, so after the threads stop it equals the
        /// hardware frames committed — not the frames decoded, which decimation and an exact
        /// seek's pre-roll pass over without paying for one.</summary>
        internal long DownloadsTotal => Interlocked.Read(ref _downloadsTotal);

        /// <summary>
        /// True when the current serial's frames have been thinned on the decode side (see
        /// <see cref="PresentDecimator"/>): the queued frames are not consecutive source frames,
        /// so a frame step — which presents the next QUEUED frame — would skip over frames. The
        /// owner re-primes with an exact seek at the playhead first (a seek adopts a new serial,
        /// whose paused decode is dense), so a step after playback lands on the true next source
        /// frame. Any thread.
        /// </summary>
        public bool QueueSparse => Volatile.Read(ref _sparseSerial) == Volatile.Read(ref _activeSerial);

        /// <summary>Test/diagnostic: called after each lone keyframe decode of the
        /// <see cref="DecodeTier.KeyframesOnly"/> tier with the key packet's source pts ticks and
        /// the pts of the newest frame that decode got out of the decoder (MinValue for none) —
        /// the keyframe's own, when the drain did its job. Decode thread.</summary>
        internal Action<long, long> KeyOnlyProbe { get; set; }

        /// <summary>Test/diagnostic: called for every packet the decode loop sends to the decoder or
        /// drops unsent (a skim, the key latch — see <see cref="_needKey"/>), just before it does,
        /// with its source pts ticks (MinValue for none), whether it is a key packet, and whether it
        /// is sent (false = dropped). Decode thread; blocking it stands in for a slow decode.</summary>
        internal Action<long, bool, bool> PacketProbe { get; set; }

        /// <summary>Test/diagnostic: observes every frame this worker commits to its frame queue
        /// (<c>presented: false</c> — the frames decimation kept) and every frame it hands to
        /// its sink (<c>presented: true</c>), with its source pts ticks. Set before
        /// <see cref="Start"/>; invoked on the decode and present threads.</summary>
        internal Action<bool, long> FrameProbe { get; set; }

        /// <summary>Test/diagnostic: observes every frame the decoder puts out, with its source pts
        /// ticks, before decimation or an exact seek's discard judges it — a frame the decoder
        /// skipped never shows. Set before <see cref="Start"/>; invoked on the decode thread, so
        /// blocking it stands in for a slower decoder (the benchmarks' simulated weak GPU).</summary>
        internal Action<long> DecodeProbe { get; set; }

        /// <summary>One line of decode/present state for a failing test to print (diagnostic).</summary>
        internal string Describe()
            => $"worker(decodeAlive={_decodeThread?.IsAlive}, presentAlive={_presentThread?.IsAlive}, " +
               $"decodeSerial={_decodeSerial}, activeSerial={Volatile.Read(ref _activeSerial)}, " +
               $"immediateReq={Volatile.Read(ref _presentImmediateOnce)}, immediateMinSerial={Volatile.Read(ref _immediateMinSerial)}, " +
               $"decoded={Interlocked.Read(ref _decodedCount)}, dropped={Interlocked.Read(ref _droppedTotal)}, eofPresented={_eofPresented}, " +
               $"tier={_governor?.Tier}, requiredFps={_governor?.LastRequiredRate:F0}, lagMs={(_governor?.LastLagTicks ?? 0) / TimeSpan.TicksPerMillisecond})";

        private void OpenDecoder(bool tryHardware)
        {
            var st = _demuxer.GetStream(_streamIndex);
            _codec = ffmpeg.avcodec_find_decoder(st->codecpar->codec_id);
            if (_codec == null)
                throw new InvalidOperationException("No decoder for codec " + st->codecpar->codec_id);

            _ctx = ffmpeg.avcodec_alloc_context3(_codec);
            if (_ctx == null)
                throw new OutOfMemoryException("avcodec_alloc_context3 failed");

            int err = ffmpeg.avcodec_parameters_to_context(_ctx, st->codecpar);
            if (err < 0)
                throw new InvalidOperationException("avcodec_parameters_to_context: " + FFmpegLoader.ErrorToString(err));

            _ctx->pkt_timebase = st->time_base;
            SourceWidth = st->codecpar->width;
            SourceHeight = st->codecpar->height;

            bool hwReady = false;
            if (tryHardware && HardwareDeviceType != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE)
            {
                AVBufferRef* device = null;
                err = ffmpeg.av_hwdevice_ctx_create(&device, HardwareDeviceType, null, null, 0);
                if (err >= 0)
                {
                    _hwDeviceRef = device;
                    _ctx->hw_device_ctx = ffmpeg.av_buffer_ref(device);

                    // D3D11VA decodes into a fixed pool of surfaces, and an exact seek holds one
                    // of them outside the decoder for as long as it decodes forward
                    // (_heldSeekFrame). Were the pool to run dry mid-seek every frame would fail,
                    // and HandleDecodeError would read that as a broken hardware decoder and drop
                    // to software for good, silently. Defensive margin, not a measured need:
                    // FFmpeg already sizes an H.264/HEVC pool at four surfaces past the 16-frame
                    // DPB maximum, and with this set to 0 a 16-reference, 3-B-frame pyramid
                    // stream (max_dec_frame_buffering 16), 1440p and 3440x1440 recordings all
                    // played, scrubbed and exact-seeked on D3D11VA without a fallback (GitHub
                    // #187, NVIDIA). Two surfaces cover the held frame with one to spare should a
                    // driver or codec path count tighter than that — a few MB of VRAM a pipe.
                    _ctx->extra_hw_frames = 2;
                    _getFormatDelegate = GetFormatCallback;
                    _ctx->get_format = new AVCodecContext_get_format_func
                    {
                        Pointer = Marshal.GetFunctionPointerForDelegate(_getFormatDelegate),
                    };
                    hwReady = true;
                }
            }

            if (!hwReady)
            {
                _ctx->thread_count = 0; // auto (frame+slice threading)
            }

            err = ffmpeg.avcodec_open2(_ctx, _codec, null);
            if (err < 0)
            {
                if (hwReady)
                {
                    // hardware path failed to open — throw the device away and go software.
                    CloseDecoder();
                    OpenDecoder(tryHardware: false);
                    return;
                }

                throw new InvalidOperationException("avcodec_open2: " + FFmpegLoader.ErrorToString(err));
            }

            _isHw = hwReady;
        }

        /// <summary>The hardware decoder to try on this OS, or NONE where there is not one we
        /// use. VideoToolbox is to macOS what D3D11VA is to Windows: always present, no driver or
        /// SDK for the user to install, and it decodes H.264/HEVC on the media engine rather than
        /// the CPU.</summary>
        private static AVHWDeviceType HardwareDeviceType =>
            OperatingSystem.IsWindows() ? AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA
            : OperatingSystem.IsMacOS() ? AVHWDeviceType.AV_HWDEVICE_TYPE_VIDEOTOOLBOX
            : AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;

        /// <summary>The opaque pixel format frames arrive in on <see cref="HardwareDeviceType"/> —
        /// the one <c>get_format</c> must pick and the download path must recognize.</summary>
        private static AVPixelFormat HardwarePixelFormat =>
            OperatingSystem.IsWindows() ? AVPixelFormat.AV_PIX_FMT_D3D11
            : OperatingSystem.IsMacOS() ? AVPixelFormat.AV_PIX_FMT_VIDEOTOOLBOX
            : AVPixelFormat.AV_PIX_FMT_NONE;

        private AVPixelFormat GetFormatCallback(AVCodecContext* s, AVPixelFormat* fmts)
        {
            var wanted = HardwarePixelFormat;
            for (AVPixelFormat* p = fmts; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
            {
                if (*p == wanted)
                    return *p;
            }

            // no d3d11 on offer — pick the first software format; the decoder proceeds in sw
            // inside the same context (frames simply arrive as sw frames).
            _isHw = false;
            return *fmts;
        }

        private void CloseDecoder()
        {
            if (_ctx != null)
            {
                var c = _ctx;
                ffmpeg.avcodec_free_context(&c);
                _ctx = null;
            }

            if (_hwDeviceRef != null)
            {
                var r = _hwDeviceRef;
                ffmpeg.av_buffer_unref(&r);
                _hwDeviceRef = null;
            }

            _getFormatDelegate = null;
            _isHw = false;
        }

        public void Start()
        {
            _running = true;
            _decodeThread = new Thread(DecodeLoop) { Name = $"prisc-vdec-{_streamIndex}", IsBackground = true };
            _presentThread = new Thread(PresentLoop) { Name = $"prisc-vpres-{_streamIndex}", IsBackground = true };
            _decodeThread.Start();
            _presentThread.Start();
        }

        /// <summary>Called by the controller *before* the demux flush: records what the decode
        /// thread should do when it adopts the post-seek serial.</summary>
        public void PrepareSeek(TimeSpan target, SeekMode mode)
        {
            Interlocked.Exchange(ref _pendingSeekTargetTicks, target.Ticks);
            Interlocked.Exchange(ref _pendingSeekExact, mode == SeekMode.Exact ? 1 : 0);
            Interlocked.Exchange(ref _immediateMinSerial, _packets.Serial + 1);

            // The request is a fresh token, never a plain 1: the present thread reads the flag,
            // runs Present() (sws_scale + sink), and only then clears it — and a back-to-back
            // seek can run this PrepareSeek inside that window. With a 0/1 flag the deferred
            // clear belonging to the PREVIOUS seek's frame erased the new request, and the new
            // seek's frame then sat in the queue forever: not immediate, and paused, so nothing
            // was ever delivered (the seek-lands-nothing hang). The token lets the present
            // thread clear only the request it actually served (CompareExchange below).
            Interlocked.Exchange(ref _presentImmediateOnce, Interlocked.Increment(ref _immediateRequestId));
        }

        /// <summary>Called by the controller *after* the demux flush: unblocks the pipeline and
        /// resets eof state.</summary>
        public void OnSeeked(int newSerial)
        {
            Interlocked.Exchange(ref _immediateMinSerial, newSerial);
            _eofPresented = false;

            // before the flush, which unblocks a decode thread parked in Reserve(): the pre-seek
            // frame it was holding gets queued before that thread sees the new serial, and has to
            // read as stale, or a frame step asked for right after this seek would present it.
            // The demuxer has already queued the new serial's packets, so the decode thread may
            // have adopted it and committed post-seek frames by now: they stay, or the next frame
            // step skips the ones flushed here.
            Interlocked.Exchange(ref _activeSerial, newSerial);
            _frames.FlushExcept(newSerial);
            WakePresent();
        }

        /// <summary>Present the next queued frame regardless of the clock (frame step).</summary>
        public void RequestStep(TaskCompletionSource tcs, Action<TimeSpan> presented)
        {
            _stepTcs = tcs;
            _stepPresented = presented;
            Interlocked.Exchange(ref _stepOnce, 1);
            WakePresent();
        }

        public void WakePresent() => _presentWake.Set();

        // ---------------- decode thread ----------------

        private void DecodeLoop()
        {
            while (_running)
            {
                if (!_packets.Get(_pkt, out int serial, out bool eof))
                    break; // stopped

                if (serial != _decodeSerial)
                    AdoptSerial(serial);

                if (eof)
                {
                    // drain the codec, then queue an EOF marker so the present thread knows the
                    // last real frame has passed through. A seek targeted at/past the last frame
                    // may still be holding that frame as its floor candidate — flush it first.
                    ffmpeg.avcodec_send_packet(_ctx, null);
                    ReceiveFrames(serial);
                    if (!CommitHeldSeekFrame(serial))
                        break;
                    int slot = _frames.Reserve();
                    if (slot < 0)
                        break;
                    _frames.Commit(slot, serial, long.MaxValue, eof: true);
                    continue;
                }

                bool key = (_pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0;
                if (_governor != null)
                {
                    if (key)
                        _governor.OnKeyPacket(PacketSourceTicks(), NextIndexKeySourceTicks());
                    if (GovernPacket(serial, key) == DecodeTier.KeyframesOnly)
                    {
                        if (!_needKey)
                            DiscardInFlight(); // a skim starts: see DiscardInFlight
                        DecodeKeyframeOnly(serial);
                        continue;
                    }
                }

                if (_needKey && !key)
                {
                    // no references to decode it against (see _needKey): the queue now skips it
                    PacketProbe?.Invoke(PacketSourceTicks(), false, false);
                    ffmpeg.av_packet_unref(_pkt);
                    Interlocked.Increment(ref _keySkippedCount);
                    Volatile.Write(ref _sparseSerial, serial);
                    continue;
                }

                long prerollPts = ApplyPrerollSkip();
                PacketProbe?.Invoke(prerollPts, key, true);

                long t0 = Stopwatch.GetTimestamp();
                int ret = ffmpeg.avcodec_send_packet(_ctx, _pkt);
                Interlocked.Add(ref _decodeTicks, Stopwatch.GetTimestamp() - t0);
                ffmpeg.av_packet_unref(_pkt);

                if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    // decoder wants frames pulled first; drain then drop this packet's resend —
                    // should not happen with our receive-after-every-send pattern.
                    ReceiveFrames(serial);
                    continue;
                }

                if (ret < 0)
                {
                    HandleDecodeError(ret);
                    continue;
                }

                _consecutiveErrors = 0;
                if (key)
                    _needKey = false; // references from here on
                _seekPreroll.RecordSent(prerollPts);
                ReceiveFrames(serial);
            }
        }

        private void AdoptSerial(int serial)
        {
            ffmpeg.avcodec_flush_buffers(_ctx);
            _frames.Flush();
            _decodeSerial = serial;
            Interlocked.Exchange(ref _activeSerial, serial);
            _lastPtsTicks = long.MinValue;
            _decimator.Reset();
            _governor?.Discontinuity();
            _needKey = false; // the demuxer's seek starts the serial at a keyframe

            // a floor candidate held for the previous seek is stale now
            ffmpeg.av_frame_unref(_heldSeekFrame);
            _heldSeekTicks = long.MinValue;

            long target = Interlocked.Read(ref _pendingSeekTargetTicks);
            bool exact = Volatile.Read(ref _pendingSeekExact) == 1;
            _exactDiscardTicks = (target != long.MinValue && exact) ? target : long.MinValue;
            _seekPreroll.Begin(_exactDiscardTicks);
        }

        /// <summary>Commits the exact-seek floor candidate (the newest decoded frame with
        /// <c>pts &lt;= target</c>) to the frame queue — downloading it now, if it is a hardware
        /// surface — and ends the discard phase. Returns false only when the queue was stopped.
        /// Decode thread only.</summary>
        private bool CommitHeldSeekFrame(int serial)
        {
            _exactDiscardTicks = long.MinValue;

            // nothing is dominated past the floor: every frame from here on is shown
            _seekPreroll.End();
            SetSkipFrame(AVDiscard.AVDISCARD_DEFAULT);

            if (_heldSeekTicks == long.MinValue)
                return true;

            long heldPts = _heldSeekTicks;
            _heldSeekTicks = long.MinValue;
            return QueueFrame(serial, _heldSeekFrame, heldPts);
        }

        /// <summary>
        /// The exact-seek pre-roll's packet rule for the packet in <see cref="_pkt"/>, applied
        /// after the governor (which is suspended while a seek discards, so it has just asked for
        /// full decoding): a dominated packet (see <see cref="ExactSeekPreroll"/>) goes in with
        /// <c>skip_frame = AVDISCARD_NONREF</c>, which drops it if nothing references it — it
        /// cannot be the frame the seek lands on — and decodes it as usual otherwise. A GOP of
        /// recorder output is about two thirds non-reference B-frames, so a seek late in a GOP
        /// decodes about a third of the frames it used to. Any other packet of an ungoverned pipe
        /// is decoded in full; a governed pipe's keeps what its governor set. Packets without a
        /// pts are never skipped. Returns the packet's pts ticks (MinValue for none), for
        /// <see cref="ExactSeekPreroll.RecordSent"/> once the decoder accepts it. Decode thread
        /// only.
        /// </summary>
        private long ApplyPrerollSkip()
        {
            long pts = _pkt->pts == ffmpeg.AV_NOPTS_VALUE ? long.MinValue : StreamToTicks(_pkt->pts);
            if (_seekPreroll.IsDominated(pts))
            {
                SetSkipFrame(AVDiscard.AVDISCARD_NONREF);
                Interlocked.Increment(ref _prerollDominatedCount);
            }
            else if (_governor == null)
            {
                SetSkipFrame(AVDiscard.AVDISCARD_DEFAULT);
            }

            return pts;
        }

        /// <summary>Sets the codec context's <c>skip_frame</c> (read per packet as it is sent;
        /// see <see cref="GovernPacket"/>). Decode thread only.</summary>
        private void SetSkipFrame(AVDiscard discard)
        {
            if (_ctx != null && _ctx->skip_frame != discard)
                _ctx->skip_frame = discard;
        }

        /// <summary>
        /// Consults the governor for the packet in <see cref="_pkt"/> and applies its tier's
        /// <c>skip_frame</c> to the codec context (frame threads pick it up per packet; toggling
        /// it mid-stream was measured clean on D3D11VA and software alike). Outside pure pacing —
        /// paused, an exact seek discarding, a seek's frame or a step owed — every frame matters,
        /// so the governor is suspended and decoding is full. Suspended too while nothing of the
        /// lane covers the playhead (lane 0 crossing a gap, which keeps playing): every frame the
        /// decoder puts out then is one the timeline cannot place, so there is no lag to govern,
        /// and a skim there could only drop the first frames of the clip after the gap. A
        /// suspension mid-skim leaves the decoder without references; <see cref="_needKey"/>
        /// keeps the packets up to the next keyframe out of it. Decode thread only.
        /// </summary>
        private DecodeTier GovernPacket(int serial, bool key)
        {
            DecodeTier tier;
            double knownSlope = _sourceSlopeAtPlayhead?.Invoke() ?? double.NaN;
            bool unplaced = _sourceSlopeAtPlayhead != null && double.IsNaN(knownSlope);
            if (unplaced || !PacingOnly(serial))
            {
                _governor.Suspend();
                tier = DecodeTier.Full;
            }
            else
            {
                // the next keyframe, through the timeline (the content up to it may play at another
                // speed than the playhead's — a fast item's tail): the one the index names, else
                // the latest it can be by the key interval, which is only good for bounding a hold
                long nextKey = _governor.NextKeySrcTicks;
                bool nextKeyKnown = nextKey != long.MinValue;
                long interval = _governor.KeyIntervalTicks, lastKey = _governor.LastKeySrcTicks;
                if (!nextKeyKnown && interval != long.MinValue && lastKey != long.MinValue)
                    nextKey = lastKey + interval;
                tier = _governor.Decide(
                    WallTicks(), _clock.Position.Ticks, _clock.Rate, knownSlope,
                    key, key ? PacketClockTicks() : long.MinValue,
                    nextKey != long.MinValue ? ToClockTicks(nextKey) : long.MinValue, nextKeyKnown);
            }

            SetSkipFrame(tier == DecodeTier.Full ? AVDiscard.AVDISCARD_DEFAULT : AVDiscard.AVDISCARD_NONREF);

            if (tier != DecodeTier.Full)
            {
                // the decoder now skips source frames, so the queue is no longer consecutive (a
                // non-reference skip is invisible from here, so any packet sent under it counts)
                Volatile.Write(ref _sparseSerial, serial);
                if ((int)tier > Volatile.Read(ref _governorTierMax))
                    Volatile.Write(ref _governorTierMax, (int)tier);
            }

            return tier;
        }

        /// <summary>
        /// The <see cref="DecodeTier.KeyframesOnly"/> tier for the packet in <see cref="_pkt"/>: a
        /// non-key packet is dropped unsent; a key packet is decoded on its own — sent, then the
        /// decoder drained (a NULL packet) and flushed. The drain is what makes the keyframe come
        /// out now: a frame-threaded software decoder holds one frame per thread in flight and,
        /// fed nothing but keyframes, emitted nothing until the end of the file. D3D11VA emits a
        /// keyframe at once anyway, but one code path for both keeps the behaviour identical.
        /// The flush leaves the decoder ready for the next key packet (a drained decoder accepts
        /// nothing until flushed), and a key packet is always a clean place to start.
        /// Decode thread only.
        /// </summary>
        private void DecodeKeyframeOnly(int serial)
        {
            // either way the decoder is left without references for what follows (see _needKey)
            _needKey = true;
            if ((_pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) == 0)
            {
                PacketProbe?.Invoke(PacketSourceTicks(), false, false);
                ffmpeg.av_packet_unref(_pkt);
                Interlocked.Increment(ref _keySkippedCount);
                return;
            }

            long keyPts = KeyOnlyProbe != null || PacketProbe != null ? PacketSourceTicks() : long.MinValue;
            PacketProbe?.Invoke(keyPts, true, true);
            long t0 = Stopwatch.GetTimestamp();
            int ret = ffmpeg.avcodec_send_packet(_ctx, _pkt);
            Interlocked.Add(ref _decodeTicks, Stopwatch.GetTimestamp() - t0);
            ffmpeg.av_packet_unref(_pkt);
            if (ret < 0 && ret != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                HandleDecodeError(ret); // may reopen the decoder; the drain below is then a no-op
            else
                _consecutiveErrors = 0;

            ffmpeg.avcodec_send_packet(_ctx, null);
            int frames = ReceiveFrames(serial);
            ffmpeg.avcodec_flush_buffers(_ctx);
            KeyOnlyProbe?.Invoke(keyPts, frames > 0 ? _lastPtsTicks : long.MinValue);
        }

        /// <summary>
        /// A keyframe skim starts while the decoder holds references (its last packet went in as
        /// usual): the decoder is flushed, and what it still had in flight — sent, not yet put
        /// out — is thrown away. All of it is late: a skim starts only when the decoder is behind
        /// the playhead (the GOP-tail cut, when even the next keyframe is due already — see
        /// <see cref="DecodeGovernor"/>), and the frames in flight come before that. Draining them
        /// instead paid each one's download and admission for nothing but a late picture, and on a
        /// frame-threaded software decoder that is a frame per thread — a dozen at small sizes on a
        /// many-core machine — which pushed the keyframe decoding should resume at past where it
        /// was still close to the playhead, and the skim ran on for another GOP. Unflushed, those
        /// frames stayed inside the decoder instead, and the keyframe the skim ends at went into a
        /// decoder that never saw the packets dropped before it: harmless for an IDR picture, but
        /// the leading pictures of an open-GOP keyframe (an HEVC CRA, an x264 open-GOP I-frame)
        /// would decode against references that were dropped, into garbage; a flushed decoder
        /// knows to drop them. Decode thread only.
        /// </summary>
        private void DiscardInFlight() => ffmpeg.avcodec_flush_buffers(_ctx);

        /// <summary>The clock-domain instant of the packet in <see cref="_pkt"/>, or MinValue
        /// when it has no timestamp.</summary>
        private long PacketClockTicks()
        {
            long src = PacketSourceTicks();
            return src == long.MinValue ? long.MinValue : ToClockTicks(src);
        }

        /// <summary>The source instant of the packet in <see cref="_pkt"/> (its pts, else its
        /// dts — for a keyframe they coincide), or MinValue when it carries neither.</summary>
        private long PacketSourceTicks()
        {
            long pts = _pkt->pts != ffmpeg.AV_NOPTS_VALUE ? _pkt->pts : _pkt->dts;
            if (pts == ffmpeg.AV_NOPTS_VALUE)
                return long.MinValue;
            return StreamToTicks(pts);
        }

        /// <summary>A stream timestamp in ticks — the one conversion every pts in this worker
        /// goes through, so a packet's and its frame's instants compare exactly.</summary>
        private long StreamToTicks(long pts) => (long)(pts * ffmpeg.av_q2d(_timeBase) * TimeSpan.TicksPerSecond);

        private static long WallTicks()
            => (long)(Stopwatch.GetTimestamp() * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency));

        /// <summary>Pulls every frame the decoder has ready. Returns how many it received.</summary>
        private int ReceiveFrames(int serial)
        {
            int received = 0;
            while (_running)
            {
                long t0 = Stopwatch.GetTimestamp();
                int ret = ffmpeg.avcodec_receive_frame(_ctx, _decFrame);
                long t1 = Stopwatch.GetTimestamp();

                if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) || ret == ffmpeg.AVERROR_EOF)
                    return received;

                if (ret < 0)
                {
                    HandleDecodeError(ret);
                    return received;
                }

                Interlocked.Add(ref _decodeTicks, t1 - t0);
                Interlocked.Increment(ref _decodedCount);
                _consecutiveErrors = 0;
                received++;

                // the pts comes off the decoded frame itself (a hw surface carries its props), so
                // the frame can be judged before anything is paid for it. A discarded frame still
                // advances _lastPtsTicks: a NOPTS successor extrapolates from it.
                long ptsTicks = PtsToTicks(_decFrame);
                _lastPtsTicks = ptsTicks;
                DecodeProbe?.Invoke(ptsTicks);

                if ((_decimator.Enabled || _governor != null) && !AdmitForPresent(serial, ptsTicks))
                {
                    // its presentation slot already has a frame: no download, no queue slot, no
                    // present-thread wake (GitHub #187). The queue now skips this source frame.
                    ffmpeg.av_frame_unref(_decFrame);
                    Interlocked.Increment(ref _decimatedCount);
                    Volatile.Write(ref _sparseSerial, serial);
                    continue;
                }

                if (_exactDiscardTicks != long.MinValue)
                {
                    // Exact seek: decode forward from the keyframe with floor semantics — the
                    // frame to present is the NEWEST one with pts <= target (the frame whose
                    // span covers the target, matching the composer's hold-last lookup). It is
                    // held rather than committed so a later, closer at-or-before frame can
                    // replace it; the first frame past the target flushes it. Nearest-frame
                    // rounding here would overshoot: an end-of-timeline seek targets the last
                    // kept source instant (out-point − 1), and rounding up would present the
                    // first frame the edit trimmed away. A hardware candidate is held as its GPU
                    // surface: of the frames a seek passes over only the one it lands on is
                    // downloaded (a seek late in a 2 s GOP of a 180 fps recording used to
                    // download hundreds).
                    if (ptsTicks <= _exactDiscardTicks)
                    {
                        ffmpeg.av_frame_unref(_heldSeekFrame);
                        ffmpeg.av_frame_move_ref(_heldSeekFrame, _decFrame);
                        _heldSeekTicks = ptsTicks;
                        continue;
                    }

                    if (!CommitHeldSeekFrame(serial))
                    {
                        ffmpeg.av_frame_unref(_decFrame);
                        return received;
                    }
                }

                if (!QueueFrame(serial, _decFrame, ptsTicks))
                    return received;
            }

            return received;
        }

        /// <summary>
        /// Moves a decoded frame into a frame-queue slot and commits it: a software frame by
        /// reference, a hardware one by downloading it into the slot (see <see cref="Download"/>).
        /// <paramref name="src"/> is always consumed (left empty). The slot is reserved before the
        /// download, so the download can write straight into the slot's own buffer; whether the
        /// frame is worth that is decided before this is called. Returns false only when the
        /// queue was stopped. Decode thread only.
        /// </summary>
        private bool QueueFrame(int serial, AVFrame* src, long ptsTicks)
        {
            int slot = _frames.Reserve();
            if (slot < 0)
            {
                ffmpeg.av_frame_unref(src);
                return false;
            }

            var dst = _frames.GetFrame(slot);
            if (src->format == (int)HardwarePixelFormat)
            {
                int err = Download(slot, src, dst);
                ffmpeg.av_frame_unref(src);
                if (err < 0)
                {
                    _frames.CancelReserve(slot);
                    if (++_consecutiveDownloadErrors >= FallbackErrorCount && _isHw)
                        FallBackToSoftware(); // see _consecutiveDownloadErrors
                    return true;
                }

                _consecutiveDownloadErrors = 0;
            }
            else
            {
                ffmpeg.av_frame_move_ref(dst, src);
            }

            _frames.Commit(slot, serial, ptsTicks, eof: false);
            FrameProbe?.Invoke(false, ptsTicks);
            return true;
        }

        /// <summary>
        /// GPU→CPU download (NV12, or P010 for 10-bit) of the hardware frame
        /// <paramref name="src"/> into the reserved <paramref name="slot"/>'s frame
        /// <paramref name="dst"/>: into the slot's persistent buffer
        /// (<see cref="FrameQueue.PooledDownloadTarget"/>), which <paramref name="dst"/> then
        /// references. ~2-3 ms at 1440p on PCIe, measured as "transfer". On Apple Silicon the
        /// surface is already in shared memory, so this is a format-conversion copy rather than a
        /// bus transfer. A pooled download that fails is retried into fresh memory, the way the
        /// worker always downloaded; if the pooled transfer itself failed and that one works,
        /// pooling is off for this worker from then on (and the pool released). Returns an FFmpeg
        /// error code (negative on failure; <paramref name="dst"/> is then left empty). Decode
        /// thread only.
        /// </summary>
        private int Download(int slot, AVFrame* src, AVFrame* dst)
        {
            long tx0 = Stopwatch.GetTimestamp();
            if (SimulateDownloadFailure)
                return ffmpeg.AVERROR_EXTERNAL;

            bool tryPool = _pooledDownload && src->hw_frames_ctx != null;
            bool poolTransferFailed = false;
            int err = -1;
            if (tryPool)
            {
                // the surface's software format is what av_hwframe_transfer_data picks for a fresh
                // frame (D3D11VA and VideoToolbox both offer exactly it), so a pooled and a fresh
                // download produce the same picture
                var hwFrames = (AVHWFramesContext*)src->hw_frames_ctx->data;
                var pool = _frames.PooledDownloadTarget(slot, src->width, src->height, hwFrames->sw_format);
                if (pool == null)
                {
                    err = ffmpeg.AVERROR(ffmpeg.ENOMEM);
                }
                else
                {
                    err = ffmpeg.av_hwframe_transfer_data(pool, src, 0);
                    poolTransferFailed = err < 0;
                    if (err >= 0)
                        err = ffmpeg.av_frame_ref(dst, pool);
                }
            }

            if (err < 0)
            {
                ffmpeg.av_frame_unref(dst);
                err = ffmpeg.av_hwframe_transfer_data(dst, src, 0); // allocates dst
                if (err >= 0 && poolTransferFailed)
                {
                    // the transfer itself would not write into a caller's buffer where a plain
                    // one works: this platform cannot pool. (A failed allocation or ref says
                    // nothing of the sort, and keeps pooling on.) Its buffers are dead weight now
                    _pooledDownload = false;
                    _frames.ReleaseDownloadBuffers();
                }
            }

            if (err >= 0)
                err = ffmpeg.av_frame_copy_props(dst, src);
            if (err < 0)
                ffmpeg.av_frame_unref(dst);

            Interlocked.Add(ref _transferTicks, Stopwatch.GetTimestamp() - tx0);
            Interlocked.Increment(ref _downloadedCount);
            Interlocked.Increment(ref _downloadsTotal);
            return err;
        }

        /// <summary>Runs a decoded frame past the governor (which tracks the decoder's position
        /// and speed from it while pacing) and the decimator, which applies only while the frame's
        /// presentation is pure pacing (see <see cref="PacingOnly"/>). False discards the frame.
        /// Decode thread only.</summary>
        private bool AdmitForPresent(int serial, long ptsTicks)
        {
            bool active = PacingOnly(serial);
            long clockTicks = ToClockTicks(ptsTicks);
            if (active)
                _governor?.OnFrame(ptsTicks, clockTicks);
            return !_decimator.Enabled || _decimator.Admit(clockTicks, _clock.Position.Ticks, _clock.Rate, active);
        }

        /// <summary>Whether frames are being presented by pacing alone right now (see
        /// <see cref="PresentDecimator.IsActive"/>) — the only time a frame may be thinned out, by
        /// the decimator or the governor. The immediate request counts as owed only for this
        /// serial or later, exactly as the present thread reads it. Decode thread only.</summary>
        private bool PacingOnly(int serial) => PresentDecimator.IsActive(
            playing: _isPlaying(),
            exactSeekDiscarding: _exactDiscardTicks != long.MinValue,
            immediateOwed: Volatile.Read(ref _presentImmediateOnce) != 0 && serial >= Volatile.Read(ref _immediateMinSerial),
            stepOwed: Volatile.Read(ref _stepOnce) != 0);

        /// <summary>Source pts → the clock's domain (see <see cref="_sourceToClock"/>).</summary>
        private long ToClockTicks(long ptsTicks) => _sourceToClock == null ? ptsTicks : _sourceToClock(ptsTicks);

        private long PtsToTicks(AVFrame* frame)
        {
            long pts = frame->best_effort_timestamp;
            if (pts == ffmpeg.AV_NOPTS_VALUE)
                return _lastPtsTicks == long.MinValue ? 0 : _lastPtsTicks + _frameDurTicks;
            return StreamToTicks(pts);
        }

        private void HandleDecodeError(int error)
        {
            _consecutiveErrors++;
            if (_isHw && _consecutiveErrors >= FallbackErrorCount)
                FallBackToSoftware();
        }

        /// <summary>Hardware decoding is misbehaving — fall back to software in place. The fresh
        /// decoder has no references, so output resumes at the next keyframe (see
        /// <see cref="_needKey"/>); software frames never download, so the queue's download
        /// buffers are released. Decode thread only.</summary>
        private void FallBackToSoftware()
        {
            CloseDecoder();
            OpenDecoder(tryHardware: false);
            _consecutiveErrors = 0;
            _consecutiveDownloadErrors = 0;
            _needKey = true;
            _frames.ReleaseDownloadBuffers();
        }

        // ---------------- present thread ----------------

        private void PresentLoop()
        {
            while (_running)
            {
                int slot = _frames.PeekWait(100, out int serial, out long ptsTicks, out bool eof);
                if (slot < 0)
                    continue; // timeout or stopping; loop re-checks _running

                if (serial != Volatile.Read(ref _activeSerial))
                {
                    _frames.Release(slot); // stale pre-seek frame
                    continue;
                }

                if (eof)
                {
                    _eofPresented = true;
                    _frames.Release(slot);
                    // hold until new frames arrive (seek) — PeekWait blocks on the empty queue.
                    continue;
                }

                int immediateReq = Volatile.Read(ref _presentImmediateOnce);
                bool immediate = immediateReq != 0
                                 && serial >= Volatile.Read(ref _immediateMinSerial);

                // a seek's frame is where a step asked for meanwhile starts from, not the step
                bool step = !immediate && Volatile.Read(ref _stepOnce) == 1;

                if (!immediate && !step)
                {
                    if (!_isPlaying())
                    {
                        // paused: hold the frame for later.
                        _presentWake.Reset();
                        _presentWake.Wait(100);
                        continue;
                    }

                    // pacing runs in wall time: the clock advances Rate clock-ticks per wall tick
                    // (see PresentPacing for why both the sleep and the lateness need it).
                    long clockPtsTicks = ToClockTicks(ptsTicks);
                    long now = _clock.Position.Ticks;
                    var timing = PresentPacing.Classify(clockPtsTicks, now, _clock.Rate, _lateThresholdWallTicks, out int sleepMs);
                    if (timing == PresentTiming.Early)
                    {
                        _presentWake.Reset();
                        _presentWake.Wait(sleepMs);
                        continue; // re-evaluate: clock/seek/pause may have changed
                    }

                    // a late frame goes only when a newer one is already due behind it; with
                    // nothing newer, the late frame is still the best picture there is. Dropping
                    // every late frame froze the preview outright once decoding fell behind the
                    // clock for good (GitHub #187) — choppy beats frozen.
                    if (timing == PresentTiming.Late
                        && _frames.HasNewerReady(slot, out long nextPtsTicks)
                        && PresentPacing.IsSuperseded(ToClockTicks(nextPtsTicks), now))
                    {
                        Interlocked.Increment(ref _droppedTotal);
                        _frames.Release(slot);
                        continue;
                    }
                }

                var pts = new TimeSpan(ptsTicks);
                Present(slot, pts);
                _frames.Release(slot);

                if (immediate)
                {
                    // consume only the request this frame served: a newer PrepareSeek may have
                    // replaced the token while Present() ran, and its request must survive for
                    // its own frame (see PrepareSeek). When it did, this frame is pre-new-seek
                    // content by definition, so it must not report as a seek landing either —
                    // the callback would drag the paused position back to the old target.
                    if (Interlocked.CompareExchange(ref _presentImmediateOnce, 0, immediateReq) == immediateReq)
                        _immediatePresented?.Invoke(this, pts);
                }

                if (step)
                {
                    Interlocked.Exchange(ref _stepOnce, 0);
                    var cb = _stepPresented;
                    _stepPresented = null;
                    cb?.Invoke(pts);
                    var tcs = _stepTcs;
                    _stepTcs = null;
                    tcs?.TrySetResult();
                }
            }
        }

        private void Present(int slot, TimeSpan pts)
        {
            var sink = _sinkAccessor();
            if (sink == null)
            {
                Interlocked.Increment(ref _presentedCount);
                return; // no surface bound; treat as presented for pacing purposes
            }

            var frame = _frames.GetFrame(slot);
            int srcW = frame->width, srcH = frame->height;
            if (srcW <= 0 || srcH <= 0)
                return;

            ComputePresentSize(srcW, srcH, out int dstW, out int dstH);

            var target = sink.BeginFrame(dstW, dstH);
            if (target.Address == IntPtr.Zero)
                return;

            long c0 = Stopwatch.GetTimestamp();

            _sws = ffmpeg.sws_getCachedContext(_sws, srcW, srcH, (AVPixelFormat)frame->format,
                dstW, dstH, AVPixelFormat.AV_PIX_FMT_BGRA, (int)SwsFlags.SWS_BILINEAR, null, null, null);

            for (uint i = 0; i < 4; i++)
            {
                _srcData[i] = frame->data[i];
                _srcStride[i] = frame->linesize[i];
            }

            _dstData[0] = (byte*)target.Address;
            _dstStride[0] = target.RowBytes;
            _dstData[1] = _dstData[2] = _dstData[3] = null;
            _dstStride[1] = _dstStride[2] = _dstStride[3] = 0;

            ffmpeg.sws_scale(_sws, _srcData, _srcStride, 0, srcH, _dstData, _dstStride);

            Interlocked.Add(ref _convertTicks, Stopwatch.GetTimestamp() - c0);

            sink.CompleteFrame(in target, pts);
            Interlocked.Increment(ref _presentedCount);
            FrameProbe?.Invoke(true, pts.Ticks);
        }

        private void ComputePresentSize(int srcW, int srcH, out int dstW, out int dstH)
        {
            int max = _options.MaxPresentHeight;
            if (max <= 0 || srcH <= max)
            {
                dstW = srcW;
                dstH = srcH;
                return;
            }

            dstH = max;
            dstW = (int)Math.Round(srcW * (double)max / srcH) & ~1;
            if (dstW < 2)
                dstW = 2;
        }

        public TrackStatistics GetIntervalStatistics()
        {
            long nowStamp = Stopwatch.GetTimestamp();
            long stamp = Interlocked.Exchange(ref _statsStampTicks, nowStamp);
            double intervalSec = Math.Max((nowStamp - stamp) / (double)Stopwatch.Frequency, 0.001);

            long decoded = Interlocked.Exchange(ref _decodedCount, 0);
            long downloaded = Interlocked.Exchange(ref _downloadedCount, 0);
            long decimated = Interlocked.Exchange(ref _decimatedCount, 0);
            long keySkipped = Interlocked.Exchange(ref _keySkippedCount, 0);
            int tierMax = Interlocked.Exchange(ref _governorTierMax, (int)(_governor?.Tier ?? DecodeTier.Full));
            long presented = Interlocked.Exchange(ref _presentedCount, 0);
            long decodeT = Interlocked.Exchange(ref _decodeTicks, 0);
            long transferT = Interlocked.Exchange(ref _transferTicks, 0);
            long convertT = Interlocked.Exchange(ref _convertTicks, 0);

            double toMs = 1000.0 / Stopwatch.Frequency;
            return new TrackStatistics
            {
                IsHardware = _isHw,
                SourceWidth = SourceWidth,
                SourceHeight = SourceHeight,
                DecodeMsPerFrame = decoded > 0 ? decodeT * toMs / decoded : 0,
                TransferMsPerFrame = downloaded > 0 ? transferT * toMs / downloaded : 0,
                ConvertMsPerFrame = presented > 0 ? convertT * toMs / presented : 0,
                PresentedFps = presented / intervalSec,
                DecodedInInterval = decoded,
                DownloadedInInterval = downloaded,
                DecimatedInInterval = decimated,
                PacketsSkippedInInterval = keySkipped,
                GovernorTier = tierMax,
                PresentedInInterval = presented,
                DroppedTotal = Interlocked.Read(ref _droppedTotal),
                FrameQueueDepth = _frames.ReadyCount,
            };
        }

        /// <summary>Stops both threads. The packet queue must already be stopped (or the decode
        /// thread would block in Get forever).</summary>
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            _running = false;
            _frames.Stop();
            _presentWake.Set();
            _decodeThread?.Join(3000);
            _presentThread?.Join(3000);

            CloseDecoder();

            if (_sws != null)
            {
                ffmpeg.sws_freeContext(_sws);
                _sws = null;
            }

            if (_decFrame != null)
            {
                var f = _decFrame;
                ffmpeg.av_frame_free(&f);
                _decFrame = null;
            }

            if (_heldSeekFrame != null)
            {
                var f = _heldSeekFrame;
                ffmpeg.av_frame_free(&f);
                _heldSeekFrame = null;
            }

            if (_pkt != null)
            {
                var p = _pkt;
                ffmpeg.av_packet_free(&p);
                _pkt = null;
            }

            _frames.Dispose();
            _presentWake.Dispose();
        }
    }
}
