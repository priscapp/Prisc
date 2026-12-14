using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Prisc.VideoSDK.Ai;
using Prisc.VideoSDK.Media;
using Prisc.VideoSDK.Model;
using Prisc.VideoSDK.Playback;
using Xunit;
using PipeFrameEvent = Prisc.VideoSDK.Playback.CompositionPlayer.PipeFrameEvent;

namespace Prisc.VideoSDK.Tests
{
    /// <summary>Small high-frame-rate clips, encoded once per test class (x264 at 320x180 is
    /// quick, but a thousand frames per clip still adds up across a theory).</summary>
    public sealed class HighFrameRateClips : IDisposable
    {
        public const int W = 320, H = 180;
        private readonly object _sync = new object();
        private readonly Dictionary<(int Fps, int Seconds), string> _clips = new Dictionary<(int, int), string>();
        private readonly List<string> _files = new List<string>();

        /// <summary>A video-only clip of <paramref name="seconds"/> at <paramref name="fps"/>
        /// whose gray level steps every frame (so the encoder sees real P/B frames, not one
        /// repeated picture).</summary>
        public string Clip(int fps, int seconds)
        {
            lock (_sync)
            {
                if (_clips.TryGetValue((fps, seconds), out var path))
                    return path;
                path = Encode(fps, seconds, W, H, gray: null);
                _clips[(fps, seconds)] = path;
                return path;
            }
        }

        /// <summary>
        /// A video-only clip like <see cref="Clip"/>, keyed every <paramref name="gopFrames"/>
        /// frames (a multiple of ten). <see cref="Mp4Writer"/> keys every 10 s of its declared
        /// rate, so the clip declares a tenth of <paramref name="gopFrames"/> as its rate and
        /// stamps its frames on the real <paramref name="fps"/> grid through the microsecond time
        /// base (the declared rate is then only the encoder's rate-control hint). x264 writes it
        /// with two B-frames, one of each pair a non-reference frame — what the decode governor's
        /// non-reference skip drops. <paramref name="smooth"/> draws a small square moving across a
        /// still gray screen instead of stepping the whole picture's gray level: nothing for
        /// x264's scene-cut detection to key on (a whole-frame level change keys it every second
        /// or two), so the clip has exactly the keyframes the GOP asks for — a long GOP stays
        /// long, and a GOP longer than the clip leaves a single keyframe.
        /// </summary>
        public string ShortGopClip(int fps, int seconds, int gopFrames, bool smooth = false)
        {
            Assert.True(gopFrames % 10 == 0, "the GOP must be a multiple of ten frames");
            lock (_sync)
            {
                var key = (fps * 100000 + gopFrames + (smooth ? 50000 : 0), seconds);
                if (_clips.TryGetValue(key, out var path))
                    return path;
                path = Encode(fps, seconds, W, H, gray: null, declaredFps: gopFrames / 10, smooth: smooth);
                _clips[key] = path;
                return path;
            }
        }

        /// <summary>
        /// A 2560x1440 clip of <paramref name="seconds"/> at <paramref name="fps"/> — GitHub
        /// #187's own size, for the hardware test of it: what broke there was the GPU→CPU download
        /// per decoded frame, whose cost goes with the resolution, not the content. So the content
        /// is the cheap one (a small square moving over a still gray screen, see
        /// <see cref="ShortGopClip"/>), which keeps the encode to seconds; a single keyframe.
        /// </summary>
        public string LargeClip(int fps, int seconds)
        {
            lock (_sync)
            {
                var key = (-fps, seconds);
                if (_clips.TryGetValue(key, out var path))
                    return path;
                path = Encode(fps, seconds, LargeW, LargeH, gray: null, smooth: true);
                _clips[key] = path;
                return path;
            }
        }

        public const int LargeW = 2560, LargeH = 1440;

        /// <summary>A person-matte sidecar for <paramref name="sourceId"/>'s stream 0 in
        /// <paramref name="cacheDir"/>: solid gray on the source's own PTS grid, plus the
        /// validating companion.</summary>
        public void WriteMatte(string cacheDir, Guid sourceId, string videoPath, int fps, int seconds)
        {
            string mattePath = AiSidecars.MattePath(cacheDir, sourceId, 0);
            Encode(fps, seconds, W / 2, H / 2, gray: 200, mattePath);
            Assert.True(AiSidecars.TryWriteCompanion(mattePath, AiSidecars.DescribeSource(videoPath, W / 2, H / 2)));
        }

        private string Encode(int fps, int seconds, int w, int h, byte? gray, string path = null, int declaredFps = 0,
            bool smooth = false)
        {
            if (path == null)
            {
                path = Path.Combine(Path.GetTempPath(), $"prisc-hfr-test-{fps}fps-{Guid.NewGuid():N}.mp4");
                lock (_sync)
                    _files.Add(path);
            }

            bool microseconds = declaredFps > 0;
            using var writer = new Mp4Writer(path, new Mp4WriterOptions
            {
                Width = w, Height = h, FpsNum = microseconds ? declaredFps : fps, FpsDen = 1,
                UseMicrosecondTimeBase = microseconds,
            });
            var bgra = new byte[w * h * 4];
            var pin = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            try
            {
                int prevX = -1;
                for (int n = 0; n < seconds * fps; n++)
                {
                    byte level = gray ?? (smooth ? (byte)128 : (byte)(n * 7 % 256));
                    int y0 = h / 2 - 8;
                    if (!smooth || n == 0)
                    {
                        for (int i = 0; i < bgra.Length; i += 4)
                        {
                            bgra[i] = bgra[i + 1] = bgra[i + 2] = level;
                            bgra[i + 3] = 0xFF;
                        }
                    }
                    else
                    {
                        // the screen is still: only the last frame's square needs painting over
                        // (a whole 1440p frame per pass would dominate the encode)
                        for (int y = y0; y < y0 + 16; y++)
                        {
                            for (int i = (y * w + prevX) * 4; i < (y * w + prevX + 16) * 4; i += 4)
                            {
                                bgra[i] = bgra[i + 1] = bgra[i + 2] = level;
                                bgra[i + 3] = 0xFF;
                            }
                        }
                    }

                    if (smooth)
                    {
                        // a small white square crossing a still gray screen, two pixels a frame
                        int x0 = n * 2 % (w - 16);
                        for (int y = y0; y < y0 + 16; y++)
                            Array.Fill(bgra, (byte)0xFF, (y * w + x0) * 4, 16 * 4);
                        prevX = x0;
                    }

                    writer.SubmitVideoFrame(pin.AddrOfPinnedObject(), w * 4, w, h,
                        microseconds ? n * 1_000_000L / fps : n);
                }
            }
            finally
            {
                pin.Free();
            }

            writer.Finish();
            return path;
        }

        public void Dispose()
        {
            foreach (var f in _files)
            {
                try { File.Delete(f); }
                catch { /* best effort */ }
            }
        }
    }

    // GitHub #187, headless: high-frame-rate playback under speed items and fast playback rates
    // must keep presenting (choppy is fine, frozen is not), presentation-slot decimation must hold
    // the presented rate to the display's, a frame step after decimated playback must land on the
    // true next source frame, and a stream and its matte must keep the same frames. Software
    // decode on tiny clips, so it runs on CI; every timing bound is generous (a slow 2-core
    // runner shares its cores with the rest of the suite) and the exact checks are on what is a
    // pure function of the pts — which frames decimation kept.
    public class HighFrameRatePlaybackTests : IClassFixture<HighFrameRateClips>
    {
        private const long Second = TimeSpan.TicksPerSecond;
        private const long Ms = TimeSpan.TicksPerMillisecond;
        private const double Grid = 60;

        private readonly HighFrameRateClips _clips;

        public HighFrameRatePlaybackTests(HighFrameRateClips clips) => _clips = clips;

        private static void RequireFFmpeg() =>
            Assert.SkipUnless(TestFFmpeg.Available, TestFFmpeg.SkipReason);

        // ------------------------------------------------------------------------------ project

        private static Project NewProject(int fps) => new Project
        {
            Output = new OutputSettings { WidthPx = HighFrameRateClips.W, HeightPx = HighFrameRateClips.H, FpsNum = fps, FpsDen = 1, SampleRate = 48000 },
        };

        /// <summary>One 1x clip of the whole file at timeline 0 (so source pts == project time),
        /// <paramref name="width"/>×<paramref name="height"/> (default: the small clips' size).</summary>
        internal static (Project Project, Guid SourceId, Item Item) ClipProject(string path, int fps, int seconds,
            int width = HighFrameRateClips.W, int height = HighFrameRateClips.H)
        {
            var project = NewProject(fps);
            project.Output.WidthPx = width;
            project.Output.HeightPx = height;
            var sourceId = Guid.NewGuid();
            project.Sources.Add(new Source
            {
                Id = sourceId,
                Path = path,
                Streams = { new SourceStream { Index = 0, Kind = StreamKind.Video, Width = width, Height = height, AvgFrameRateNum = fps, AvgFrameRateDen = 1 } },
            });
            var track = new Track { Id = Guid.NewGuid(), Kind = TrackKind.Video, Order = 0 };
            project.Tracks.Add(track);
            var item = new Item
            {
                Id = Guid.NewGuid(),
                TrackId = track.Id,
                TimelineStartTicks = 0,
                DurationTicks = seconds * Second,
                Content = new MediaContent { SourceId = sourceId, StreamIndex = 0 },
            };
            project.Items.Add(item);
            return (project, sourceId, item);
        }

        internal static void AddSpeedItem(Project project, long start, long duration, double factor)
        {
            var track = new Track { Id = Guid.NewGuid(), Kind = TrackKind.Effect, Name = "Speed", Order = project.Tracks.Count };
            project.Tracks.Add(track);
            project.Items.Add(new Item
            {
                Id = Guid.NewGuid(),
                TrackId = track.Id,
                TimelineStartTicks = start,
                DurationTicks = duration,
                Content = new SpeedContent { Factor = factor },
            });
        }

        private static VideoOpenOptions Options(string sidecars = null) => new VideoOpenOptions
        {
            EnableHardwareDecode = false,
            MaxPresentFps = Grid,
            SidecarCacheDir = sidecars,
        };

        // ------------------------------------------------------------------------------ helpers

        internal static bool WaitUntil(Func<bool> condition, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (condition())
                    return true;
                Thread.Sleep(10);
            }

            return condition();
        }

        internal static double WallMs(long stampDelta) => stampDelta * 1000.0 / Stopwatch.Frequency;

        /// <summary>The longest wall interval between consecutive presents of the picture (not the
        /// matte) inside [from, to], counting from <paramref name="from"/> to the first one and
        /// from the last one to <paramref name="to"/>: a picture frozen to the end counts in full.</summary>
        internal static double MaxPresentGapMs(IEnumerable<PipeFrameEvent> events, long from, long to)
        {
            long prev = from, max = 0;
            foreach (var e in events.Where(e => e.Presented && !e.Mask && e.Stamp > from && e.Stamp <= to).OrderBy(e => e.Stamp))
            {
                max = Math.Max(max, e.Stamp - prev);
                prev = e.Stamp;
            }

            return WallMs(Math.Max(max, to - prev));
        }

        /// <summary>
        /// The governor these tests play under: its rate trigger live (a 240 fps clip under a speed
        /// item engages non-reference skipping, part of what they cover), its lag triggers off.
        /// The lag triggers respond to how busy the machine is — a GC pause or a noisy CI
        /// neighbour can put a 2-core runner's decoder 250 ms behind for a moment — and a skim
        /// they start thins the decoded frames by load, which would make the exact checks here
        /// (which frames decimation kept, how long the picture held) depend on the machine.
        /// DecodeGovernorPlaybackTests covers the lag tiers with injected thresholds.
        /// </summary>
        internal static DecodeGovernorSettings RateOnlyGovernor { get; } = new DecodeGovernorSettings
        {
            SkipEnterLagTicks = long.MaxValue,
            KeyOnlyEnterLagTicks = long.MaxValue,
        };

        internal static (CompositionPlayer Player, ConcurrentQueue<PipeFrameEvent> Events) NewProbedPlayer()
        {
            var events = new ConcurrentQueue<PipeFrameEvent>();
            var player = new CompositionPlayer { FrameProbe = events.Enqueue, GovernorSettings = RateOnlyGovernor };
            return (player, events);
        }

        internal static async Task<long> PlayToEnd(CompositionPlayer player, int timeoutMs)
        {
            player.Play();
            long playStamp = Stopwatch.GetTimestamp();
            Assert.True(WaitUntil(() => player.State == PlayerState.Ended, timeoutMs),
                $"playback did not end: {player.DescribeTransport()}");
            await Task.Yield();
            return playStamp;
        }

        // -------------------------------------------------------------------------------- tests

        [Theory]
        [InlineData(2.0)]
        [InlineData(4.0)]
        [InlineData(10.0)]
        public async Task A_240fps_clip_keeps_presenting_through_a_speed_item(double factor)
        {
            RequireFFmpeg();

            const int fps = 240, seconds = 4;
            long regionStart = Second / 2, regionEnd = 7 * Second / 2;
            var (project, _, _) = ClipProject(_clips.Clip(fps, seconds), fps, seconds);
            AddSpeedItem(project, regionStart, regionEnd - regionStart, factor);

            var (player, events) = NewProbedPlayer();
            using (player)
            {
                await player.OpenAsync(project, Options());
                Assert.True(WaitUntil(() => events.Any(e => e.Presented), 10000), "no first frame after open");

                long playStamp = await PlayToEnd(player, 20000);
                long endStamp = Stopwatch.GetTimestamp();

                var all = events.ToArray();
                bool InRegion(long pts) => pts >= regionStart && pts < regionEnd;

                // decimation is a pure function of the pts: one kept frame per 60 Hz slot of the
                // region's wall span (3 s of source at the factor), however busy the machine — with
                // the load-driven governor tiers off (see RateOnlyGovernor); the rate-driven one may
                // swap a slot's first frame for its neighbour, never change how many are kept
                double regionWallSec = (regionEnd - regionStart) / (double)Second / factor;
                int slots = (int)Math.Round(regionWallSec * Grid);
                int committed = all.Count(e => !e.Presented && !e.Mask && e.Stamp > playStamp && InRegion(e.PtsTicks));
                Assert.InRange(committed, slots - 2, slots + 2);

                // and the picture kept moving through it: frames from inside the region reached
                // the sink, with no long freeze anywhere in playback
                int presented = all.Where(e => e.Presented && !e.Mask && InRegion(e.PtsTicks)).Select(e => e.PtsTicks).Distinct().Count();
                Assert.True(presented >= Math.Max(4, slots / 4),
                    $"only {presented} of ~{slots} region frames presented at {factor}x");
                double gap = MaxPresentGapMs(all, playStamp + 300 * Stopwatch.Frequency / 1000, endStamp - 50 * Stopwatch.Frequency / 1000);
                Assert.True(gap < 400, $"the picture froze for {gap:F0} ms at {factor}x");
            }
        }

        [Fact]
        public async Task Playback_rate_8x_keeps_presenting()
        {
            RequireFFmpeg();

            // the issue's transport case: a 60 fps clip at 8x presented nothing at all, because
            // the presenter slept clock milliseconds as wall milliseconds and judged lateness in
            // clock ticks (one frame = 2 ms of wall time at 8x)
            const int fps = 60, seconds = 12;
            var (project, _, _) = ClipProject(_clips.Clip(fps, seconds), fps, seconds);

            var (player, events) = NewProbedPlayer();
            using (player)
            {
                player.PlaybackRate = 8.0; // before the open, as the editor sets it
                await player.OpenAsync(project, Options());
                Assert.True(WaitUntil(() => events.Any(e => e.Presented), 10000), "no first frame after open");

                long playStamp = await PlayToEnd(player, 20000);
                long endStamp = Stopwatch.GetTimestamp();
                var all = events.ToArray();

                long from = playStamp + 150 * Stopwatch.Frequency / 1000;
                int presented = all.Count(e => e.Presented && !e.Mask && e.Stamp > from);
                Assert.True(presented >= 20, $"only {presented} frames presented over a 1.5 s run at 8x");
                double gap = MaxPresentGapMs(all, from, endStamp - 50 * Stopwatch.Frequency / 1000);
                Assert.True(gap < 400, $"the picture froze for {gap:F0} ms at 8x");

                // 12 s at 8x is 1.5 s of wall time — 90 refreshes, never the 720 source frames
                int committed = all.Count(e => !e.Presented && !e.Mask && e.Stamp > playStamp);
                Assert.InRange(committed, 60, 100);
            }
        }

        [Fact]
        public async Task A_forward_step_after_decimated_playback_lands_on_the_next_source_frame()
        {
            RequireFFmpeg();

            const int fps = 240, seconds = 4;
            var (project, sourceId, _) = ClipProject(_clips.Clip(fps, seconds), fps, seconds);
            var (player, events) = NewProbedPlayer();
            using (player)
            {
                await player.OpenAsync(project, Options());
                Assert.True(WaitUntil(() => events.Any(e => e.Presented), 10000), "no first frame after open");

                player.Play();
                Assert.True(WaitUntil(() => player.Position.Ticks >= Second, 10000), "playback never reached 1 s");
                player.Pause();
                Thread.Sleep(200); // let the paused pipeline settle

                // the scenario: decimation thinned the queue (240 fps at 60 Hz keeps every 4th)
                var played = events.Where(e => !e.Presented && !e.Mask).Select(e => e.PtsTicks).OrderBy(p => p).ToArray();
                long frameTicks = Second / fps;
                Assert.Contains(played.Zip(played.Skip(1), (a, b) => b - a), d => d >= 3 * frameTicks - Ms);

                var key = (sourceId, 0, 0);
                await player.StepFrameAsync(1);
                Assert.True(WaitUntil(() => player.Position.Ticks == LastPresented(events, 1), 5000),
                    $"the step never settled: position {player.Position.Ticks}, last presented {LastPresented(events, 1)}");

                // the re-prime seek presented the frame at the playhead, then the step the frame
                // right after it — one source frame, not one decimation stride
                long landed = LastPresented(events, 2), stepped = LastPresented(events, 1);
                Assert.InRange(stepped - landed, frameTicks - Ms / 2, frameTicks + Ms / 2);

                // the step re-primed densely, so the next one walks on without another seek
                int seeks = player.VideoSeekCount(key);
                await player.StepFrameAsync(1);
                Assert.True(WaitUntil(() => LastPresented(events, 1) > stepped, 5000), "the second step presented nothing");
                Assert.InRange(LastPresented(events, 1) - stepped, frameTicks - Ms / 2, frameTicks + Ms / 2);
                Assert.Equal(seeks, player.VideoSeekCount(key));
            }
        }

        [Fact]
        public async Task Hardware_playback_downloads_only_the_frames_decimation_keeps()
        {
            RequireFFmpeg();

            // decimation decides from the pts, before the GPU→CPU download (2.4-5 ms a frame at
            // 1440p, the cost #187 was about): a 240 fps clip at 60 Hz decodes every frame and
            // downloads one in four. Every download is a frame that reached the queue
            const int fps = 240, seconds = 4;
            var (project, sourceId, _) = ClipProject(_clips.Clip(fps, seconds), fps, seconds);
            var (player, events) = NewProbedPlayer();
            using (player)
            {
                await player.OpenAsync(project, new VideoOpenOptions { EnableHardwareDecode = true, MaxPresentFps = Grid });
                Assert.True(WaitUntil(() => events.Any(e => e.Presented), 10000), "no first frame after open");
                Assert.SkipWhen(player.GetStatistics().Video.FirstOrDefault()?.IsHardware != true,
                    "D3D11VA/VideoToolbox decoding is not available here");

                long decoded = 0;
                using var stop = new CancellationTokenSource();
                var poll = Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        await Task.Delay(20);
                        decoded += player.GetStatistics().Video.Sum(v => v.DecodedInInterval);
                    }
                });

                long playStamp = await PlayToEnd(player, 20000);
                stop.Cancel();
                await poll;
                decoded += player.GetStatistics().Video.Sum(v => v.DecodedInInterval);
                Assert.True(player.GetStatistics().Video[0].IsHardware, "fell back to software");

                // once the end's re-prime has landed and the paused queue is full, nothing moves:
                // downloads and commits then agree exactly
                var key = (sourceId, 0, 0);
                long Commits() => events.Count(e => !e.Presented && !e.Mask);
                long settled = -1;
                Assert.True(WaitUntil(() =>
                {
                    long c = Commits();
                    bool same = c == settled && player.VideoDownloadCount(key) == c;
                    settled = c;
                    if (!same)
                        Thread.Sleep(150);
                    return same;
                }, 10000), $"downloads {player.VideoDownloadCount(key)} never matched commits {Commits()}");

                long playedCommits = events.Count(e => !e.Presented && !e.Mask && e.Stamp > playStamp);
                Assert.True(decoded > 2 * playedCommits,
                    $"decoded {decoded}, committed {playedCommits}: decimation did not thin before the download");
            }
        }

        /// <summary>
        /// GitHub #187 as reported, on the path it was reported on: a 1440p 180 fps recording
        /// with a 2x speed item, decoded in hardware. Every decoded frame used to be downloaded
        /// from the GPU before anything decided to show it (2.4-5 ms each at 1440p), 360 source
        /// frames a second could not be downloaded in a second, every frame then arrived late,
        /// and every late frame was dropped: the region presented nothing at all, the picture
        /// frozen on its first frame while the playhead and cursor ran on. Hardware only (CI has
        /// no D3D11VA; the software stand-ins above cover the same rules on small clips), and the
        /// bounds are loose — this runs on whatever GPU the machine has, with the shipping
        /// governor: frames from inside the region must reach the sink, and the picture must never
        /// hold for long.
        /// </summary>
        [Fact]
        public async Task Hardware_1440p_180fps_clip_keeps_presenting_through_a_2x_speed_item()
        {
            RequireFFmpeg();

            const int fps = 180, seconds = 3;
            long regionStart = Second / 2, regionEnd = 5 * Second / 2;
            var (project, _, _) = ClipProject(_clips.LargeClip(fps, seconds), fps, seconds,
                HighFrameRateClips.LargeW, HighFrameRateClips.LargeH);
            AddSpeedItem(project, regionStart, regionEnd - regionStart, 2.0);

            var events = new ConcurrentQueue<PipeFrameEvent>();
            using var player = new CompositionPlayer { FrameProbe = events.Enqueue };
            await player.OpenAsync(project, new VideoOpenOptions
            {
                EnableHardwareDecode = true,
                MaxPresentFps = Grid,
                MaxPresentHeight = 1080, // the editor's, so the present thread's scale is the real one
            });
            Assert.True(WaitUntil(() => events.Any(e => e.Presented), 10000), "no first frame after open");
            Assert.SkipWhen(player.GetStatistics().Video.FirstOrDefault()?.IsHardware != true,
                "D3D11VA/VideoToolbox decoding is not available here");

            long playStamp = await PlayToEnd(player, 20000);
            long endStamp = Stopwatch.GetTimestamp();
            Assert.True(player.GetStatistics().Video[0].IsHardware, "fell back to software");

            var all = events.ToArray();
            // the region is 1 s of wall time: 60 presentation slots on the 60 Hz grid. The old
            // pipeline presented none of them; a quarter is far below what any D3D11VA device
            // that decodes 1440p at all manages once only one frame a slot is downloaded
            int presented = all.Where(e => e.Presented && !e.Mask && e.PtsTicks >= regionStart && e.PtsTicks < regionEnd)
                .Select(e => e.PtsTicks).Distinct().Count();
            Assert.True(presented >= 15, $"only {presented} frames of the 2x region presented: {player.DescribeTransport()}");
            double gap = MaxPresentGapMs(all, playStamp + 300 * Stopwatch.Frequency / 1000, endStamp - 50 * Stopwatch.Frequency / 1000);
            Assert.True(gap < 400, $"the picture froze for {gap:F0} ms");
        }

        /// <summary>The pts of the <paramref name="back"/>-th most recent picture present.</summary>
        private static long LastPresented(ConcurrentQueue<PipeFrameEvent> events, int back)
        {
            var presented = events.Where(e => e.Presented && !e.Mask).ToArray();
            return presented.Length >= back ? presented[^back].PtsTicks : long.MinValue;
        }

        [Fact]
        public async Task Decimation_keeps_a_frame_within_one_slot_of_the_last()
        {
            RequireFFmpeg();

            const int fps = 240, seconds = 4;
            var (project, _, _) = ClipProject(_clips.Clip(fps, seconds), fps, seconds);
            var (player, events) = NewProbedPlayer();
            using (player)
            {
                await player.OpenAsync(project, Options());
                await player.SeekAsync(TimeSpan.FromSeconds(3), SeekMode.Exact);
                Assert.True(WaitUntil(() => player.Position.Ticks >= 3 * Second - Second / fps, 10000), "seek never landed");

                await PlayToEnd(player, 10000);
                Thread.Sleep(300);

                long lastFrame = (long)((fps * seconds - 1) / (double)fps * Second);
                long slot = (long)(Second / Grid);
                long lastKept = events.Where(e => !e.Presented && !e.Mask).Max(e => e.PtsTicks);
                Assert.InRange(lastKept, lastFrame - slot, lastFrame + Ms);

                // the presenter got there too (bounded loosely: the stop races its last sleep)
                long lastShown = events.Where(e => e.Presented && !e.Mask).Max(e => e.PtsTicks);
                Assert.True(lastShown >= lastFrame - 100 * Ms, $"last frame shown {lastShown}, last frame {lastFrame}");
            }
        }

        /// <summary>
        /// Decimation alone (<paramref name="governed"/> false) keeps exactly the same frames in
        /// a stream and its matte: both decide from the same pts through the same mapping. The
        /// decode governor runs on the picture's pipe only (it thins by that pipe's load), and a
        /// 240 fps clip at 2x engages its non-reference skip (R = 480 against a 60 Hz grid): the
        /// picture keeps a slot's next decoded frame where the first one was a skipped
        /// non-reference B-frame — one source frame off its matte, never more (x264 never writes
        /// two non-reference frames in a row here), and the same number of frames.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_stream_and_its_matte_keep_the_same_frames(bool governed)
        {
            RequireFFmpeg();

            const int fps = 240, seconds = 4;
            string cacheDir = Path.Combine(Path.GetTempPath(), $"prisc-hfr-matte-{Guid.NewGuid():N}");
            Directory.CreateDirectory(cacheDir);
            try
            {
                string path = _clips.Clip(fps, seconds);
                var (project, sourceId, item) = ClipProject(path, fps, seconds);
                item.Effect = new VideoEffect { Kind = VideoEffectKind.BgRemove };
                AddSpeedItem(project, Second / 2, 3 * Second, 2.0);
                _clips.WriteMatte(cacheDir, sourceId, path, fps, seconds);

                var (player, events) = NewProbedPlayer();
                if (!governed)
                    player.GovernorSettings = null;
                using (player)
                {
                    await player.OpenAsync(project, Options(cacheDir));
                    Assert.Equal(2, player.DecoderOpenCount); // the picture's pipe and the matte's
                    Assert.True(WaitUntil(() => events.Any(e => e.Presented && e.Mask), 10000), "no matte frame after open");

                    long playStamp = await PlayToEnd(player, 20000);

                    // steady state inside the 2x region: decimation decided both from the same pts
                    // through the same mapping, so both pipes kept exactly the same frames
                    bool Steady(PipeFrameEvent e) => !e.Presented && e.Stamp > playStamp
                                                     && e.PtsTicks >= Second && e.PtsTicks < 3 * Second;
                    var picture = events.Where(e => Steady(e) && !e.Mask).Select(e => e.PtsTicks).ToHashSet();
                    var matte = events.Where(e => Steady(e) && e.Mask).Select(e => e.PtsTicks).ToHashSet();
                    Assert.True(picture.Count > 30, $"only {picture.Count} picture frames kept in the region");
                    string differing = $"picture kept {picture.Count}, matte {matte.Count}; differing: " +
                        string.Join(",", picture.Except(matte).Concat(matte.Except(picture)).OrderBy(p => p).Take(10));
                    if (!governed)
                    {
                        Assert.True(picture.SetEquals(matte), differing);
                        return;
                    }

                    Assert.InRange(picture.Count, matte.Count - 2, matte.Count + 2);
                    long frame = Second / fps;
                    var mattes = matte.OrderBy(p => p).ToArray();
                    foreach (long pts in picture)
                    {
                        int i = Array.BinarySearch(mattes, pts);
                        if (i >= 0)
                            continue;
                        i = ~i; // the first matte frame after pts; the picture is never ahead of its slot's first frame
                        long behind = i > 0 ? pts - mattes[i - 1] : long.MaxValue;
                        Assert.True(behind <= frame + Ms, $"picture frame {pts} is {behind} ticks past its matte; {differing}");
                    }
                }
            }
            finally
            {
                try { Directory.Delete(cacheDir, recursive: true); }
                catch { /* best effort */ }
            }
        }
    }
}
