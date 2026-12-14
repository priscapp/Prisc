using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using Prisc.UI.VideoEditor;
using Prisc.VideoSDK.Ai;
using Prisc.VideoSDK.Audio;
using Prisc.VideoSDK.Composition;
using Prisc.VideoSDK.Editing;
using Prisc.VideoSDK.Media;
using Prisc.VideoSDK.Model;
using Prisc.VideoSDK.Playback;
using SkiaSharp;
using Xunit;

namespace Prisc.VideoSDK.Tests.Performance
{
    /// <summary>The benchmarks run alone: a cell measures wall-clock responsiveness, and another
    /// test decoding beside it would be measured too.</summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class PreviewBenchmarkCollection
    {
        public const string Name = "Preview performance benchmarks";
    }

    /// <summary>
    /// Preview responsiveness benchmarks (GitHub #187): plays and scrubs real recordings through
    /// <see cref="CompositionPlayer"/> exactly as the editor does — the project built the way
    /// "Edit with Prisc" builds it, a speed item added through <see cref="EditorSession"/>, a
    /// silent audio device as the master clock — and watches the frame the preview would actually
    /// show, by pumping the <see cref="PlaybackFrameSource"/> into a CPU texture cache on its own
    /// "compositor" thread the way the editor's render loop does on every
    /// <see cref="PlaybackFrameSource.FrameArrived"/>.
    ///
    /// <para>Not CI tests: they assert nothing about the numbers (the runner's summarizer judges
    /// them) and skip unless <c>PRISC_PREVIEW_BENCH_DIR</c> names a folder of clips. Every clip
    /// × scenario is one "cell", written as one JSON object per line to
    /// <c>PRISC_PREVIEW_BENCH_OUT</c>. Environment:</para>
    /// <list type="bullet">
    /// <item><c>PRISC_PREVIEW_BENCH_DIR</c> — folder whose <c>*.mp4</c> files are the clips.</item>
    /// <item><c>PRISC_PREVIEW_BENCH_OUT</c> — JSONL file the cells are appended to.</item>
    /// <item><c>PRISC_PREVIEW_BENCH_MODE</c> — <c>hw</c> (D3D11VA, the default options),
    /// <c>sw</c> (software, all cores), <c>lowpower</c> (software, with this test host's
    /// process affinity cut to two logical cores before anything opens — FFmpeg sizes its
    /// decode thread pool from the affinity mask, so this is a two-core machine as far as
    /// decoding and our own threads go), <c>hwlowpower</c> (D3D11VA on those two cores: a
    /// laptop's CPU with a working media engine), or <c>weak</c> (<c>hwlowpower</c> plus a
    /// simulated weak GPU, see <c>PRISC_PREVIEW_BENCH_WEAK_*</c>). Run each affinity mode in
    /// its own <c>dotnet test</c> invocation: the affinity is process-wide and never
    /// restored.</item>
    /// <item><c>PRISC_PREVIEW_BENCH_WEAK_DECODE_MPXS</c> / <c>PRISC_PREVIEW_BENCH_WEAK_DL_NSPX</c>
    /// — <c>weak</c> mode's simulated GPU (defaults 500 Mpx/s and 1.5 ns/px): every frame a
    /// decoder puts out waits as long as decoding its picture at that pixel rate would take
    /// (a laptop iGPU's media engine — Intel UHD 620 class — decodes on the order of 4K60
    /// H.264, ~500 Mpx/s: 1440p at ~135 fps, 4K at ~60), and every committed hardware frame
    /// waits its pixel count times the per-pixel download cost (an NV12 1440p frame ~5.5 ms,
    /// about twice this desktop's PCIe readback). The waits are added on top of this
    /// machine's own (much faster) decode and download, on the decode thread, through the
    /// player's test probes — high-resolution timer waits, so they cost no CPU, as a slow
    /// GPU costs none. No iGPU on the benchmark machine; this is the stand-in.</item>
    /// <item><c>PRISC_PREVIEW_BENCH_LAYOUT</c> — <c>single</c> (default: the clip alone),
    /// <c>cam</c> (plus a webcam lane: <c>PRISC_PREVIEW_BENCH_CAM</c>, default
    /// <c>h720_30fps.mp4</c> in the clip folder, imported over the whole clip the way the
    /// editor imports a second file — a recording with its webcam as track 2), or
    /// <c>cammatte</c> (that, with a background-removal effect on the webcam and a matte
    /// sidecar for it: three decode pipes, the app's heaviest common project).</item>
    /// <item><c>PRISC_PREVIEW_BENCH_CLIPS</c> — comma-separated wildcards over the clip file
    /// names without extension (default <c>*</c>).</item>
    /// <item><c>PRISC_PREVIEW_BENCH_SCENARIOS</c> — comma-separated scenario tokens: <c>speed1</c>,
    /// <c>speed2</c>, <c>speed4</c>, <c>speed10</c> (a speed item over 2–6 s at that factor),
    /// <c>rate8</c> (transport PlaybackRate 8x, no speed item), <c>scrub</c> (default: all).</item>
    /// <item><c>PRISC_PREVIEW_BENCH_AFFINITY</c> — lowpower affinity mask, hex (default <c>3</c>).</item>
    /// <item><c>PRISC_PREVIEW_BENCH_MAXSEC</c> — cap on the clip's timeline length (default 10 s;
    /// keeps the 31 s real recording to a short cell).</item>
    /// <item><c>PRISC_PREVIEW_BENCH_MAXFPS</c> — sets <see cref="VideoOpenOptions.MaxPresentFps"/>
    /// (default: the option's own default), standing in for the refresh rate the editor passes
    /// — 144 or 240 for a high-refresh monitor.</item>
    /// </list>
    ///
    /// <para>Metrics (playback; the first 300 ms after Play are ignored): <c>clockRealtime</c> is
    /// output-time playhead advance per wall second over the expected rate (least-squares slope
    /// over every playhead sample in the window); <c>maxGapMs</c> the
    /// longest wall interval with no change of the visible frame's pts (including the tail up to
    /// the end of the window, so a picture frozen to the end counts in full); <c>lagP95Ms</c> the
    /// wall-time distance between the playhead and the visible frame's own output instant,
    /// sampled uniformly every 2 ms over the window (an exactly-current frame lags between 0 and
    /// one frame); <c>presentedFps</c>, <c>decodedFps</c> and <c>downloadsPerPresented</c> from
    /// the engine's interval statistics. Scrub: 25 <see cref="SeekMode.Fast"/> seeks 40 ms apart
    /// sweeping the clip, as the timeline's drag does, then the <see cref="SeekMode.Exact"/>
    /// seek its release makes at the last drag position; <c>feedbackMs</c> is the time from a
    /// drag seek to the first newly uploaded frame showing what that seek (or a later one) asked
    /// for — the keyframe at or before its target — or 0 when the frame on screen as it is issued
    /// already shows that (<c>feedbackNewUpload*</c> keep the new-upload-only numbers); <c>landingMs</c> the time from the release
    /// seek to its exact frame being visible. A second exact seek to two frames before the end
    /// of the longest GOP (<c>lateGopLandingMs</c>) measures the worst decode-forward.</para>
    /// </summary>
    [Collection(PreviewBenchmarkCollection.Name)]
    public sealed class PreviewPerformanceBenchmarks
    {
        private const long Second = TimeSpan.TicksPerSecond;
        private const long Ms = TimeSpan.TicksPerMillisecond;

        /// <summary>Where the speed item sits (project time), per the issue's repro.</summary>
        private const long SpeedStart = 2 * Second, SpeedDuration = 4 * Second;

        /// <summary>Ignored after Play: pipeline warm-up is not what the user feels as lag.</summary>
        private const long WarmupMs = 300;

        /// <summary>The window closes this long (wall) before the playhead reaches the end, so
        /// the last frame's natural hold is not scored as a freeze.</summary>
        private const long TailMarginMs = 100;

        private const int ScrubSeeks = 25;
        private const int ScrubIntervalMs = 40;

        private static readonly string[] AllPlaybackScenarios = { "speed1", "speed2", "speed4", "speed10", "rate8" };

        private static string Env(string name) => Environment.GetEnvironmentVariable(name);

        private static void RequireBench()
        {
            Assert.SkipWhen(string.IsNullOrEmpty(Env("PRISC_PREVIEW_BENCH_DIR")),
                "Preview benchmark: set PRISC_PREVIEW_BENCH_DIR (and PRISC_PREVIEW_BENCH_OUT, PRISC_PREVIEW_BENCH_MODE) to run.");
            Assert.SkipUnless(TestFFmpeg.Available, TestFFmpeg.SkipReason);
        }

        // ------------------------------------------------------------------------------- tests

        [Fact]
        public async Task Playback()
        {
            RequireBench();
            var config = BenchConfig.FromEnvironment();
            var scenarios = AllPlaybackScenarios.Where(config.WantsScenario).ToArray();
            Assert.SkipWhen(scenarios.Length == 0, "No playback scenario selected.");

            foreach (var clip in config.Clips())
            {
                foreach (var scenario in scenarios)
                    await RunCell(config, clip, scenario, () => PlaybackCell(config, clip, scenario));
            }
        }

        [Fact]
        public async Task Scrub()
        {
            RequireBench();
            var config = BenchConfig.FromEnvironment();
            Assert.SkipUnless(config.WantsScenario("scrub"), "Scrub scenario not selected.");

            foreach (var clip in config.Clips())
                await RunCell(config, clip, "scrub", () => ScrubCell(config, clip));
        }

        /// <summary>One cell: its metrics, or the failure, as one JSON line. A cell that throws
        /// is recorded and the run carries on — one broken clip must not lose a 15-minute run.</summary>
        private static async Task RunCell(BenchConfig config, ClipInfo clip, string scenario,
            Func<Task<Dictionary<string, object>>> run)
        {
            Dictionary<string, object> row;
            try
            {
                row = await run();
            }
            catch (Exception ex)
            {
                row = new Dictionary<string, object> { ["error"] = ex.GetType().Name + ": " + ex.Message };
            }

            var line = new Dictionary<string, object>
            {
                ["mode"] = config.Mode,
                ["clip"] = clip.Name,
                ["width"] = clip.Width,
                ["height"] = clip.Height,
                ["fps"] = Math.Round(clip.Fps, 3),
                ["gopSec"] = Math.Round(clip.GopSeconds, 3),
                ["scenario"] = scenario,
                ["processorCount"] = Environment.ProcessorCount,
                // what the decoders actually saw: the process mask and FFmpeg's own core count
                // (its automatic thread pool is sized from it), so a lowpower row proves itself
                ["affinityMask"] = OperatingSystem.IsWindows() || OperatingSystem.IsLinux()
                    ? "0x" + ((long)Process.GetCurrentProcess().ProcessorAffinity).ToString("x", System.Globalization.CultureInfo.InvariantCulture)
                    : null,
                ["ffmpegCpuCount"] = ffmpeg.av_cpu_count(),
                ["timestamp"] = DateTime.Now.ToString("s"),
            };
            foreach (var (k, v) in row)
                line[k] = v;

            string json = JsonSerializer.Serialize(line);
            TestContext.Current.TestOutputHelper?.WriteLine(json);
            if (!string.IsNullOrEmpty(config.OutPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(config.OutPath)));
                File.AppendAllText(config.OutPath, json + Environment.NewLine);
            }
        }

        // ---------------------------------------------------------------------------- playback

        private static async Task<Dictionary<string, object>> PlaybackCell(BenchConfig config, ClipInfo clip, string scenario)
        {
            double speed = 1, rate = 1;
            bool speedItem = false;
            if (scenario.StartsWith("speed", StringComparison.Ordinal))
            {
                speed = double.Parse(scenario.AsSpan(5), System.Globalization.CultureInfo.InvariantCulture);
                speedItem = true;
            }
            else if (scenario.StartsWith("rate", StringComparison.Ordinal))
            {
                rate = double.Parse(scenario.AsSpan(4), System.Globalization.CultureInfo.InvariantCulture);
            }

            var bench = await BuildProject(config, clip, speedItem ? speed : null);
            using var sidecars = new SidecarCleanup(bench.SidecarDir);
            var item = bench.Screen;

            using var player = new CompositionPlayer();
            player.PlaybackRate = rate; // before the open, as the editor sets it
            var weak = WeakGpu.Attach(config, player, bench);
            using var probe = new VisibleFrameProbe(player, item, bench.Cam);
            await player.OpenAsync(bench.Project, config.OpenOptions(bench.SidecarDir));
            probe.Start();

            if (!probe.WaitForFirstFrame(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("No first frame after open.");
            Thread.Sleep(200); // let the paused pipeline settle into its decode-ahead

            var stats = new StatsAccumulator(player);
            stats.Reset();

            long outDur = player.OutputDurationTicks;
            long playStamp = Stopwatch.GetTimestamp();
            player.Play();

            // wall budget: the expected run plus a generous allowance — the clock runs on audio
            // (or the stopwatch), never on the video, so a stuck pipeline still ends on time.
            double expectedWallMs = outDur / (double)Ms / rate;
            long deadlineMs = (long)(expectedWallMs * 2) + 10_000;
            long windowStart = playStamp + (long)(WarmupMs / 1000.0 * Stopwatch.Frequency);
            long windowEnd = 0;
            bool windowOpen = false;
            var wall = Stopwatch.StartNew();
            while (wall.ElapsedMilliseconds < deadlineMs)
            {
                Thread.Sleep(5);
                if (!windowOpen && Stopwatch.GetTimestamp() >= windowStart)
                {
                    // the engine counters start with the window, not with Play
                    stats.Reset();
                    weak?.ResetTotals();
                    windowStart = Stopwatch.GetTimestamp();
                    windowOpen = true;
                }
                else
                {
                    stats.Poll();
                }
                if (player.State == PlayerState.Ended)
                    break;
                long outPos = player.ToOutputTicks(player.Position.Ticks);
                if (outPos >= outDur - (long)(TailMarginMs * Ms * rate))
                {
                    windowEnd = Stopwatch.GetTimestamp();
                    break;
                }
            }

            if (windowEnd == 0)
                windowEnd = Stopwatch.GetTimestamp();
            var final = stats.Poll();
            probe.Stop();
            player.Pause();

            if (!windowOpen || windowEnd <= windowStart)
                throw new InvalidOperationException("Playback ended inside the warm-up window.");

            var playhead = probe.PlayheadSamples(player);
            var changes = probe.PtsChanges();
            double windowMs = ToMs(windowEnd - windowStart);

            // clock: the least-squares slope of output-time playhead vs wall over every sample
            // inside the window. A first/last-sample ratio was the original estimator, but each
            // sample's stamp is taken after the probe's Pump (a texture upload that can be
            // preempted for 10-20 ms under a busy decoder), and at PlaybackRate 8 the window is
            // only ~0.7 s, so one late endpoint stamp alone moved the ratio by 3% either way
            // (repeats of one cell scattered 0.966..1.022 while a 4.7 s window measured 1.0000).
            // The fit uses all ~150 samples, so endpoint jitter averages out; the endpoint ratio
            // is still reported as clockRealtimeEndpoints for comparison with older runs.
            var inWindow = playhead.Where(s => s.Stamp >= windowStart && s.Stamp <= windowEnd).ToList();
            double clockRealtime = double.NaN;
            double clockRealtimeEndpoints = double.NaN;
            if (inWindow.Count >= 2)
            {
                var a = inWindow[0];
                var b = inWindow[^1];
                clockRealtimeEndpoints = (b.OutTicks - a.OutTicks) / (double)Ms / ToMs(b.Stamp - a.Stamp) / rate;

                double mx = inWindow.Average(s => ToMs(s.Stamp - a.Stamp));
                double my = inWindow.Average(s => (s.OutTicks - a.OutTicks) / (double)Ms);
                double sxy = 0, sxx = 0;
                foreach (var s in inWindow)
                {
                    double dx = ToMs(s.Stamp - a.Stamp) - mx;
                    sxy += dx * ((s.OutTicks - a.OutTicks) / (double)Ms - my);
                    sxx += dx * dx;
                }

                clockRealtime = sxx > 0 ? sxy / sxx / rate : clockRealtimeEndpoints;
            }

            double maxGap = MaxGapMs(changes.Select(c => c.Stamp).ToList(), windowStart, windowEnd);

            // the speed region in wall time: where the playhead is inside the item's span
            double? regionMaxGap = null;
            int? regionFrames = null;
            if (speedItem)
            {
                long regionOutStart = player.ToOutputTicks(SpeedStart);
                long regionOutEnd = player.ToOutputTicks(SpeedStart + SpeedDuration);
                long rs = StampAtOutput(playhead, regionOutStart);
                long re = StampAtOutput(playhead, regionOutEnd);
                rs = Math.Max(rs, windowStart);
                re = Math.Min(re, windowEnd);
                if (re > rs)
                    regionMaxGap = Math.Round(MaxGapMs(changes.Select(c => c.Stamp).ToList(), rs, re), 1);
                regionFrames = changes.Count(c => c.ProjectTicks >= SpeedStart && c.ProjectTicks < SpeedStart + SpeedDuration
                                                  && c.Stamp > playStamp);
            }

            var lags = UniformLagsMs(playhead, changes, player, windowStart, windowEnd, rate);

            // the webcam lane, judged the same way when there is one: its own visible frame,
            // through its own clip's mapping, over the part of the window its clip covers (a
            // webcam clip shorter than the screen's ends early, and its last frame's hold after
            // that is the timeline's, not a freeze)
            double? camMaxGap = null, camLagP95 = null, camVisibleFps = null;
            if (bench.Cam != null)
            {
                var camChanges = probe.PtsChanges(cam: true);
                long camEnd = StampAtOutput(playhead, player.ToOutputTicks(bench.Cam.TimelineStart + bench.Cam.DurationTicks));
                camEnd = Math.Min(windowEnd, camEnd - (long)(TailMarginMs / 1000.0 * Stopwatch.Frequency));
                if (camEnd > windowStart)
                {
                    camMaxGap = Math.Round(MaxGapMs(camChanges.Select(c => c.Stamp).ToList(), windowStart, camEnd), 1);
                    camLagP95 = Round(Percentile(UniformLagsMs(playhead, camChanges, player, windowStart, camEnd, rate), 0.95), 1);
                    camVisibleFps = Math.Round(camChanges.Count(c => c.Stamp >= windowStart && c.Stamp <= camEnd) / ToMs(camEnd - windowStart) * 1000, 1);
                }
            }

            double windowSec = windowMs / 1000.0;
            var row = new Dictionary<string, object>
            {
                ["speed"] = speed,
                ["rate"] = rate,
                ["hwActive"] = final.IsHardware,
                ["maxPresentFps"] = config.EffectiveMaxPresentFps,
                ["windowMs"] = Math.Round(windowMs, 1),
                ["expectedWallMs"] = Math.Round(expectedWallMs, 1),
                ["clockRealtime"] = Round(clockRealtime, 4),
                ["clockRealtimeEndpoints"] = Round(clockRealtimeEndpoints, 4),
                ["maxGapMs"] = Math.Round(maxGap, 1),
                ["regionMaxGapMs"] = regionMaxGap,
                ["regionVisibleFrames"] = regionFrames,
                ["lagP50Ms"] = Round(Percentile(lags, 0.50), 1),
                ["lagP95Ms"] = Round(Percentile(lags, 0.95), 1),
                ["lagMaxMs"] = Round(lags.Count > 0 ? lags.Max() : double.NaN, 1),
                ["visibleFrames"] = changes.Count(c => c.Stamp >= windowStart && c.Stamp <= windowEnd),
                ["visibleFps"] = Math.Round(changes.Count(c => c.Stamp >= windowStart && c.Stamp <= windowEnd) / windowSec, 1),
                ["presentedFps"] = Math.Round(final.WindowPresented / windowSec, 1),
                ["decodedFps"] = Math.Round(final.WindowDecoded / windowSec, 1),
                ["downloadsPerPresented"] = final.IsHardware == true && final.WindowPresented > 0
                    ? Math.Round(final.WindowDownloads / (double)final.WindowPresented, 3) : null,
                ["decodedPerPresented"] = final.WindowPresented > 0
                    ? Math.Round(final.WindowDecoded / (double)final.WindowPresented, 3) : null,
                ["droppedInWindow"] = final.WindowDropped,
                ["decodeMsPerFrame"] = Round(final.DecodeMsPerFrame, 3),
                ["transferMsPerFrame"] = Round(final.TransferMsPerFrame, 3),
                ["convertMsPerFrame"] = Round(final.ConvertMsPerFrame, 3),
                ["maxGovernorTier"] = final.MaxGovernorTier,
                ["tier2Fraction"] = final.Tier2Fraction,
                ["gopWallMs"] = Math.Round(clip.GopSeconds * 1000 / (speed * rate), 1),
                ["layout"] = config.Layout,
                ["pipes"] = final.WindowPresentedPerPipe.Count,
                ["presentedFpsPerPipe"] = final.WindowPresentedPerPipe.Select(n => Math.Round(n / windowSec, 1)).ToArray(),
                ["camMaxGapMs"] = camMaxGap,
                ["camLagP95Ms"] = camLagP95,
                ["camVisibleFps"] = camVisibleFps,
                ["weakDecodeMpxs"] = weak?.DecodeMpxs,
                ["weakDownloadNsPerPx"] = weak?.DownloadNsPerPx,
                ["weakDecodeWaitMsPerSec"] = weak != null ? Math.Round(weak.DecodeWaitMs / windowSec, 1) : null,
                ["weakDownloadWaitMsPerSec"] = weak != null ? Math.Round(weak.DownloadWaitMs / windowSec, 1) : null,
                ["sleep1Ms"] = Math.Round(MeasureSleep1Ms(), 2),
            };
            return row;
        }

        // ------------------------------------------------------------------------------- scrub

        private static async Task<Dictionary<string, object>> ScrubCell(BenchConfig config, ClipInfo clip)
        {
            var bench = await BuildProject(config, clip, null);
            using var sidecars = new SidecarCleanup(bench.SidecarDir);
            var item = bench.Screen;

            using var player = new CompositionPlayer();
            WeakGpu.Attach(config, player, bench);
            using var probe = new VisibleFrameProbe(player, item, bench.Cam);
            await player.OpenAsync(bench.Project, config.OpenOptions(bench.SidecarDir));
            probe.Start();
            if (!probe.WaitForFirstFrame(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("No first frame after open.");
            Thread.Sleep(300);

            long dur = item.DurationTicks;
            long frameDur = (long)(Second / clip.Fps);
            var targets = new long[ScrubSeeks];
            for (int i = 0; i < ScrubSeeks; i++)
                targets[i] = (long)(dur * (0.05 + 0.78 * i / (ScrubSeeks - 1)));

            // drag: fire-and-forget Fast seeks, as Timeline_Scrubbed does, on a 40 ms cadence
            var issued = new long[ScrubSeeks];
            long s0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < ScrubSeeks; i++)
            {
                WaitUntilStamp(s0 + (long)(i * ScrubIntervalMs / 1000.0 * Stopwatch.Frequency));
                issued[i] = Stopwatch.GetTimestamp();
                _ = player.SeekAsync(TimeSpan.FromTicks(targets[i]), SeekMode.Fast);
            }

            // release: the Exact seek FinishScrubAsync makes at the last drag position
            WaitUntilStamp(issued[^1] + (long)(ScrubIntervalMs / 1000.0 * Stopwatch.Frequency));
            long releaseTarget = targets[^1];
            long releaseStamp = Stopwatch.GetTimestamp();
            _ = player.SeekAsync(TimeSpan.FromTicks(releaseTarget), SeekMode.Exact);
            var landing = probe.WaitForExact(item.SourceIn(releaseTarget), frameDur, releaseStamp, TimeSpan.FromSeconds(10));

            // the worst decode-forward: two frames before the end of the longest GOP inside the clip
            Thread.Sleep(300);
            long lateTarget = clip.LateGopTarget(item, frameDur);
            long lateStamp = Stopwatch.GetTimestamp();
            _ = player.SeekAsync(TimeSpan.FromTicks(lateTarget), SeekMode.Exact);
            var lateLanding = probe.WaitForExact(item.SourceIn(lateTarget), frameDur, lateStamp, TimeSpan.FromSeconds(10));

            probe.Stop();

            // feedback: per drag seek, the first newly uploaded frame after it that shows what it
            // (or a later drag seek) asked for — the keyframe at or before the target (a Fast
            // seek's frame), anything up to the target itself tolerated.
            //
            // A seek whose answer is already on screen when it is issued is answered at once (0 ms):
            // a Fast seek shows the keyframe at or before its target, so on a long GOP several
            // consecutive drag positions ask for the very keyframe the screen already shows, and
            // the user sees the right picture whether or not the engine re-uploads it. Counting only
            // new uploads scored those seeks by the next keyframe the drag crossed — hundreds of
            // milliseconds on the 4.2 s-GOP real recording when the decoder was slow. The strict
            // new-upload-only numbers are still reported (feedbackNewUpload*).
            var uploads = probe.Uploads();
            var feedback = new List<double>();
            var feedbackNewUpload = new List<double>();
            int unanswered = 0, alreadyVisible = 0;
            for (int i = 0; i < ScrubSeeks; i++)
            {
                double? strict = FirstMatchingUploadMs(i);
                if (strict is { } sv)
                    feedbackNewUpload.Add(sv);

                Upload? visible = null;
                foreach (var u in uploads)
                {
                    if (u.Stamp >= issued[i])
                        break;
                    visible = u;
                }

                long src0 = item.SourceIn(targets[i]);
                long kf0 = clip.KeyframeAtOrBefore(src0);
                if (visible is { } vis && vis.Pts >= kf0 - frameDur && vis.Pts <= src0 + frameDur)
                {
                    alreadyVisible++;
                    feedback.Add(0);
                }
                else if (strict is { } v)
                {
                    feedback.Add(v);
                }
                else
                {
                    unanswered++;
                }
            }

            double? FirstMatchingUploadMs(int i)
            {
                double? ms = null;
                foreach (var u in uploads)
                {
                    if (u.Stamp < issued[i])
                        continue;
                    bool matches = false;
                    for (int j = i; j < ScrubSeeks && !matches; j++)
                    {
                        long src = item.SourceIn(targets[j]);
                        long kf = clip.KeyframeAtOrBefore(src);
                        matches = u.Pts >= kf - frameDur && u.Pts <= src + frameDur;
                    }
                    if (matches)
                    {
                        ms = ToMs(u.Stamp - issued[i]);
                        break;
                    }
                }

                return ms;
            }

            return new Dictionary<string, object>
            {
                ["seeks"] = ScrubSeeks,
                ["feedbackMedianMs"] = Round(Percentile(feedback, 0.5), 1),
                ["feedbackP95Ms"] = Round(Percentile(feedback, 0.95), 1),
                ["feedbackMaxMs"] = Round(feedback.Count > 0 ? feedback.Max() : double.NaN, 1),
                ["feedbackAlreadyVisible"] = alreadyVisible,
                ["feedbackNewUploadMedianMs"] = Round(Percentile(feedbackNewUpload, 0.5), 1),
                ["feedbackNewUploadP95Ms"] = Round(Percentile(feedbackNewUpload, 0.95), 1),
                ["feedbackNewUploadMaxMs"] = Round(feedbackNewUpload.Count > 0 ? feedbackNewUpload.Max() : double.NaN, 1),
                ["unanswered"] = unanswered,
                ["uploadsDuringDrag"] = uploads.Count(u => u.Stamp >= issued[0] && u.Stamp < releaseStamp),
                ["landingMs"] = landing is { } l ? Math.Round(l, 1) : null,
                ["landed"] = landing != null,
                ["lateGopTargetSec"] = Math.Round(lateTarget / (double)Second, 3),
                ["lateGopLandingMs"] = lateLanding is { } ll ? Math.Round(ll, 1) : null,
                ["lateGopLanded"] = lateLanding != null,
                ["hwActive"] = probe.LastStatsIsHardware(player),
                ["layout"] = config.Layout,
            };
        }

        // ----------------------------------------------------------------------------- project

        /// <summary>What a cell plays: the project, the screen clip the metrics follow, the
        /// webcam clip (null for the single layout), and each pipe's picture size for the weak
        /// mode's simulated GPU.</summary>
        private sealed record BenchProject(Project Project, ScreenItem Screen, ScreenItem Cam, string SidecarDir,
            Dictionary<Guid, long> PixelsBySource, long MattePixels);

        /// <summary>The project "Edit with Prisc" opens the clip as, capped to
        /// <see cref="BenchConfig.MaxSeconds"/>, with a speed item over 2–6 s added through the
        /// editor's own command when <paramref name="speedFactor"/> is given. The cam layouts
        /// import the webcam clip over it through the editor's own import (a second video row
        /// above the screen at half canvas width, its audio a second row), capped the same way;
        /// cammatte adds a background-removal effect on it and writes its matte sidecar (solid
        /// gray at the analysis size on the webcam's own frame grid) into a fresh cache folder
        /// the player is opened with.</summary>
        private static async Task<BenchProject> BuildProject(BenchConfig config, ClipInfo clip, double? speedFactor)
        {
            var (project, problem) = await SingleFileProject.BuildAsync(clip.Path);
            if (project == null)
                throw new InvalidOperationException("Could not build the project: " + problem);

            var editor = new EditorSession(project, null, null);
            var screenSourceId = project.Sources.Single().Id;
            var pixels = new Dictionary<Guid, long> { [screenSourceId] = (long)clip.Width * clip.Height };

            Guid camSourceId = Guid.Empty;
            string sidecarDir = null;
            long mattePixels = 0;
            if (config.Layout != "single")
            {
                var camProbe = MediaProbe.ProbeDetailed(config.CamPath);
                var cam = camProbe.VideoStreams[0];
                var created = editor.ImportMedia(config.CamPath, camProbe, 0, AudioSilenceScan.FindSilentStreams(config.CamPath, camProbe.AudioStreams));
                var camVideo = created.FirstOrDefault(i => i.Content is MediaContent m && m.StreamIndex == cam.StreamIndex)
                               ?? throw new InvalidOperationException("The webcam clip imported no video item.");
                camSourceId = ((MediaContent)camVideo.Content).SourceId;
                pixels[camSourceId] = (long)cam.Width * cam.Height;

                if (config.Layout == "cammatte")
                {
                    editor.EditItem(camVideo.Id, i => i.Effect = new VideoEffect { Kind = VideoEffectKind.BgRemove });
                    sidecarDir = Path.Combine(Path.GetTempPath(), $"prisc-bench-sidecars-{Guid.NewGuid():N}");
                    Directory.CreateDirectory(sidecarDir);
                    var (mw, mh) = MatteGenerator.AnalysisSize(cam.Width, cam.Height);
                    mattePixels = (long)mw * mh;
                    string mattePath = AiSidecars.MattePath(sidecarDir, camSourceId, cam.StreamIndex);
                    File.Copy(MatteTemplate(config.CamPath, cam, camProbe.DurationTicks, mw, mh), mattePath);
                    if (!AiSidecars.TryWriteCompanion(mattePath, AiSidecars.DescribeSource(config.CamPath, mw, mh)))
                        throw new InvalidOperationException("Could not write the matte sidecar's companion.");
                }
            }

            long cap = (long)(config.MaxSeconds * Second);
            foreach (var it in editor.Project.Items.Where(i => i.Content is MediaContent && i.DurationTicks > cap).ToList())
                editor.EditItem(it.Id, i => i.DurationTicks = cap);

            if (speedFactor is { } factor)
            {
                var speed = editor.AddSpeedEffect(SpeedStart, SpeedDuration)
                            ?? throw new InvalidOperationException("The speed item could not be placed.");
                editor.EditItem(speed.Id, i =>
                {
                    i.TimelineStartTicks = SpeedStart;
                    i.DurationTicks = SpeedDuration;
                });
                editor.SetSpeedFactor(speed.Id, factor);
            }

            var snapshot = editor.SnapshotForPlayer();
            ScreenItem VideoItemOf(Guid sourceId)
            {
                var video = snapshot.Items.FirstOrDefault(i => i.Content is MediaContent m && m.SourceId == sourceId
                                                               && snapshot.Sources.Any(s => s.Id == m.SourceId
                                                                   && s.Streams.Any(st => st.Index == m.StreamIndex && st.Kind == StreamKind.Video)))
                            ?? throw new InvalidOperationException("The project has no video item for a source.");
                var media = (MediaContent)video.Content;
                if (media.Speed != 1.0 || media.Freeze)
                    throw new InvalidOperationException("The benchmark maps frames assuming a 1x clip.");
                return new ScreenItem(media.SourceId, media.StreamIndex, video.TimelineStartTicks, media.SourceInTicks, video.DurationTicks);
            }

            return new BenchProject(snapshot, VideoItemOf(screenSourceId),
                camSourceId != Guid.Empty ? VideoItemOf(camSourceId) : null, sidecarDir, pixels, mattePixels);
        }

        private static readonly object MatteTemplateSync = new object();
        private static readonly Dictionary<string, string> MatteTemplates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>A matte for <paramref name="camPath"/>, encoded once per run and copied per
        /// cell (each cell's import gives the webcam a fresh source id, and the sidecar is named
        /// after it): solid gray at <paramref name="w"/>×<paramref name="h"/>, one frame per
        /// webcam frame on its pts grid — what the decoder pays for is the frame count and
        /// size, not the content.</summary>
        private static unsafe string MatteTemplate(string camPath, VideoStreamProbe cam, long durationTicks, int w, int h)
        {
            lock (MatteTemplateSync)
            {
                if (MatteTemplates.TryGetValue(camPath, out var existing) && File.Exists(existing))
                    return existing;

                string path = Path.Combine(Path.GetTempPath(), $"prisc-bench-matte-{Guid.NewGuid():N}.mp4");
                int fpsNum = cam.AvgFrameRateNum > 0 ? cam.AvgFrameRateNum : 30;
                int fpsDen = cam.AvgFrameRateDen > 0 ? cam.AvgFrameRateDen : 1;
                long frames = (long)Math.Ceiling(durationTicks / (double)Second * fpsNum / fpsDen);
                using (var writer = new Mp4Writer(path, new Mp4WriterOptions { Width = w, Height = h, FpsNum = fpsNum, FpsDen = fpsDen }))
                {
                    var bgra = new byte[w * h * 4];
                    Array.Fill(bgra, (byte)200);
                    fixed (byte* p = bgra)
                    {
                        for (long n = 0; n < frames; n++)
                            writer.SubmitVideoFrame((IntPtr)p, w * 4, w, h, n);
                    }

                    writer.Finish();
                }

                if (MatteTemplates.Count == 0)
                {
                    // the templates outlive every cell; the test host's exit is their end
                    AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                    {
                        lock (MatteTemplateSync)
                        {
                            foreach (var t in MatteTemplates.Values)
                            {
                                try { File.Delete(t); }
                                catch (IOException) { }
                                catch (UnauthorizedAccessException) { }
                            }
                        }
                    };
                }

                MatteTemplates[camPath] = path;
                return path;
            }
        }

        /// <summary>The screen clip: what the probe looks up, and the project↔source mapping of a
        /// 1x clip (pts − in-point + start).</summary>
        private sealed record ScreenItem(Guid SourceId, int StreamIndex, long TimelineStart, long SourceInTicks, long DurationTicks)
        {
            public long ToProject(long pts) => TimelineStart + (pts - SourceInTicks);
            public long SourceIn(long projectTicks) => SourceInTicks + (projectTicks - TimelineStart);
        }

        // ---------------------------------------------------------------------- visible frames

        private readonly record struct Upload(long Stamp, long Pts, long ProjectTicks);

        private readonly record struct PlayheadSample(long Stamp, long ProjectTicks, long OutTicks);

        /// <summary>
        /// The editor's compositor, minus the drawing: a thread that wakes on every
        /// <see cref="PlaybackFrameSource.FrameArrived"/> (or every few ms), pumps the frame
        /// source into a CPU <see cref="FrameTextureCache"/> and looks the screen clip's frame up
        /// — the frame a composed preview would show at that instant. Every newly uploaded frame
        /// is recorded with its wall stamp, and the playhead is sampled on each wake.
        /// </summary>
        private sealed class VisibleFrameProbe : IDisposable
        {
            private readonly CompositionPlayer _player;
            private readonly ScreenItem _item;
            private readonly ScreenItem _cam;
            private readonly AutoResetEvent _arrived = new AutoResetEvent(false);
            private readonly List<Upload> _uploads = new List<Upload>();
            private readonly List<Upload> _camUploads = new List<Upload>();
            private readonly List<(long Stamp, long ProjectTicks)> _playhead = new List<(long, long)>();
            private readonly object _sync = new object();
            private Thread _thread;
            private volatile bool _stop;
            private Action _handler;

            public VisibleFrameProbe(CompositionPlayer player, ScreenItem item, ScreenItem cam = null)
            {
                _player = player;
                _item = item;
                _cam = cam;
            }

            public void Start()
            {
                _handler = () => _arrived.Set();
                _player.FrameSource.FrameArrived += _handler;
                _thread = new Thread(Run) { Name = "bench-compositor", IsBackground = true };
                _thread.Start();
            }

            private void Run()
            {
                using var factory = new CpuSurfaceFactory();
                using var cache = new FrameTextureCache(factory);
                SKImage last = null, lastCam = null;
                while (!_stop)
                {
                    _arrived.WaitOne(4);
                    if (_stop)
                        break;

                    if (_player.TryGetFrameSource(out var source, out long tl))
                    {
                        source.Pump(cache);
                        long stamp = Stopwatch.GetTimestamp();
                        bool got = source.TryGetFrame(_item.SourceId, _item.StreamIndex, 0, out var frame);
                        FrameRef camFrame = default;
                        bool gotCam = _cam != null && source.TryGetFrame(_cam.SourceId, _cam.StreamIndex, 0, out camFrame);
                        lock (_sync)
                        {
                            if (got && !ReferenceEquals(frame.Image, last))
                            {
                                last = frame.Image;
                                _uploads.Add(new Upload(stamp, frame.PtsTicks, _item.ToProject(frame.PtsTicks)));
                            }

                            if (gotCam && !ReferenceEquals(camFrame.Image, lastCam))
                            {
                                lastCam = camFrame.Image;
                                _camUploads.Add(new Upload(stamp, camFrame.PtsTicks, _cam.ToProject(camFrame.PtsTicks)));
                            }

                            _playhead.Add((stamp, tl));
                        }
                    }
                }
            }

            public bool WaitForFirstFrame(TimeSpan timeout)
            {
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < timeout)
                {
                    lock (_sync)
                    {
                        if (_uploads.Count > 0)
                            return true;
                    }
                    Thread.Sleep(10);
                }

                return false;
            }

            /// <summary>Waits for the exact-seek frame for source instant <paramref name="src"/>
            /// (the newest frame at or before it) to be uploaded after <paramref name="since"/>;
            /// returns the wall ms it took, or null on timeout (a seek that landed nothing).</summary>
            public double? WaitForExact(long src, long frameDur, long since, TimeSpan timeout)
            {
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < timeout)
                {
                    lock (_sync)
                    {
                        for (int i = _uploads.Count - 1; i >= 0 && _uploads[i].Stamp >= since; i--)
                        {
                            var u = _uploads[i];
                            if (u.Pts <= src + Ms / 2 && u.Pts > src - frameDur - Ms / 2)
                            {
                                // the earliest such upload after the seek
                                long first = u.Stamp;
                                for (int j = i - 1; j >= 0 && _uploads[j].Stamp >= since; j--)
                                {
                                    var p = _uploads[j];
                                    if (p.Pts <= src + Ms / 2 && p.Pts > src - frameDur - Ms / 2)
                                        first = p.Stamp;
                                }
                                return ToMs(first - since);
                            }
                        }
                    }
                    Thread.Sleep(2);
                }

                return null;
            }

            public List<Upload> Uploads(bool cam = false)
            {
                lock (_sync)
                    return new List<Upload>(cam ? _camUploads : _uploads);
            }

            /// <summary>Uploads whose pts differs from the one before: what playback metrics
            /// count as the picture moving (a re-presented identical frame is not progress).</summary>
            public List<Upload> PtsChanges(bool cam = false)
            {
                var all = Uploads(cam);
                var changes = new List<Upload>();
                long lastPts = long.MinValue;
                foreach (var u in all)
                {
                    if (u.Pts == lastPts)
                        continue;
                    lastPts = u.Pts;
                    changes.Add(u);
                }

                return changes;
            }

            public List<PlayheadSample> PlayheadSamples(CompositionPlayer player)
            {
                List<(long Stamp, long ProjectTicks)> raw;
                lock (_sync)
                    raw = new List<(long, long)>(_playhead);
                return raw.Select(s => new PlayheadSample(s.Stamp, s.ProjectTicks, player.ToOutputTicks(s.ProjectTicks))).ToList();
            }

            public bool? LastStatsIsHardware(CompositionPlayer player)
            {
                var v = player.GetStatistics().Video;
                return v.Length > 0 ? v[0].IsHardware : null;
            }

            public void Stop()
            {
                _stop = true;
                _arrived.Set();
                _thread?.Join(5000);
                if (_handler != null)
                    _player.FrameSource.FrameArrived -= _handler;
                _handler = null;
            }

            public void Dispose()
            {
                if (!_stop)
                    Stop();
                _arrived.Dispose();
            }
        }

        // ----------------------------------------------------------------------- engine stats

        /// <summary>Sums the engine's interval statistics over the measured window (they reset
        /// on read, so they are polled and accumulated), over every video pipe — the picture,
        /// a webcam lane and a matte alike — with the presented count also kept per pipe (in
        /// statistics order: the primary first). The governor tier is tracked as its
        /// maximum.</summary>
        private sealed class StatsAccumulator
        {
            private readonly CompositionPlayer _player;
            private long _droppedAtReset = -1;
            private double _decodeMsSum, _transferMsSum, _convertMsSum;

            public StatsAccumulator(CompositionPlayer player) => _player = player;

            public long WindowPresented { get; private set; }
            public long WindowDecoded { get; private set; }
            public long WindowDownloads { get; private set; }
            public long WindowDropped { get; private set; }
            public List<long> WindowPresentedPerPipe { get; } = new List<long>();
            /// <summary>True only if every poll of the window saw every track decoding in hardware:
            /// a mid-cell fallback to software (what extra_hw_frames guards against) must show.</summary>
            public bool? IsHardware { get; private set; }

            /// <summary>The highest tier any poll of the window saw — of the window only: a skim
            /// during the warm-up would otherwise unlock the summarizer's tier-2 bounds for a
            /// window that never left tier 0/1.</summary>
            public int? MaxGovernorTier { get; private set; }

            /// <summary>Polls of the window that saw tier 2 on some track, over all polls of the
            /// window (null without a tier statistic): how much of the cell the skim covered.</summary>
            public double? Tier2Fraction => _polls == 0 ? null : _tier2Polls / (double)_polls;

            private int _polls, _tier2Polls;
            public double DecodeMsPerFrame => WindowDecoded > 0 ? _decodeMsSum / WindowDecoded : double.NaN;
            public double TransferMsPerFrame => WindowDownloads > 0 ? _transferMsSum / WindowDownloads : double.NaN;
            public double ConvertMsPerFrame => WindowPresented > 0 ? _convertMsSum / WindowPresented : double.NaN;

            public void Reset()
            {
                var s = _player.GetStatistics();
                _droppedAtReset = s.Video.Sum(v => v.DroppedTotal);
                WindowPresented = WindowDecoded = WindowDownloads = WindowDropped = 0;
                _decodeMsSum = _transferMsSum = _convertMsSum = 0;
                IsHardware = null;
                MaxGovernorTier = null;
                _polls = _tier2Polls = 0;
                WindowPresentedPerPipe.Clear();
            }

            public StatsAccumulator Poll()
            {
                var s = _player.GetStatistics();
                _polls++;
                bool tier2 = false;
                for (int i = 0; i < s.Video.Length; i++)
                {
                    var v = s.Video[i];
                    IsHardware = (IsHardware ?? true) && v.IsHardware;
                    WindowPresented += v.PresentedInInterval;
                    WindowDecoded += v.DecodedInInterval;
                    WindowDownloads += v.DownloadedInInterval;
                    while (WindowPresentedPerPipe.Count <= i)
                        WindowPresentedPerPipe.Add(0);
                    WindowPresentedPerPipe[i] += v.PresentedInInterval;
                    _decodeMsSum += v.DecodeMsPerFrame * v.DecodedInInterval;
                    _transferMsSum += v.TransferMsPerFrame * v.DownloadedInInterval; // per download
                    _convertMsSum += v.ConvertMsPerFrame * v.PresentedInInterval;
                    MaxGovernorTier = Math.Max(MaxGovernorTier ?? 0, v.GovernorTier);
                    tier2 |= v.GovernorTier >= 2;
                }

                if (tier2)
                    _tier2Polls++;

                WindowDropped = s.Video.Sum(v => v.DroppedTotal) - _droppedAtReset;
                return this;
            }
        }

        // ------------------------------------------------------------------------- weak device

        /// <summary>
        /// The weak mode's simulated GPU (see <c>PRISC_PREVIEW_BENCH_WEAK_*</c>): hooks the
        /// player's test probes so every frame a decoder puts out waits out a slow media engine's
        /// decode time for its picture, and every hardware frame committed waits out a slow
        /// readback — on the decode thread, so the pipe's throughput is what a weak GPU's would
        /// be. Charged per decoded frame rather than per packet sent: a packet the decoder
        /// skips (non-reference skipping) is discarded before it is decoded and costs a slow GPU
        /// next to nothing, and a per-packet charge made the governor's first tier look useless.
        /// The download wait comes after the commit rather than before it (the probe fires
        /// there), so the frame is queued a download early, but the decode thread is held for
        /// exactly as long.
        /// </summary>
        private sealed class WeakGpu
        {
            private long _decodeWaitTicks, _downloadWaitTicks;

            public double DecodeMpxs { get; private init; }
            public double DownloadNsPerPx { get; private init; }
            public double DecodeWaitMs => Interlocked.Read(ref _decodeWaitTicks) / (double)Ms;
            public double DownloadWaitMs => Interlocked.Read(ref _downloadWaitTicks) / (double)Ms;

            /// <summary>Restarts the wait totals: called as the measured window opens, so they
            /// cover the same span as the engine statistics.</summary>
            public void ResetTotals()
            {
                Interlocked.Exchange(ref _decodeWaitTicks, 0);
                Interlocked.Exchange(ref _downloadWaitTicks, 0);
            }

            /// <summary>Hooks <paramref name="player"/> (before its open) when the mode is weak;
            /// returns null otherwise.</summary>
            public static WeakGpu Attach(BenchConfig config, CompositionPlayer player, BenchProject bench)
            {
                if (!config.Weak)
                    return null;

                var weak = new WeakGpu
                {
                    DecodeMpxs = config.WeakDecodeMpxs,
                    DownloadNsPerPx = config.WeakDownloadNsPerPx,
                };
                long Pixels(CompositionPlayer.PipeFrameEvent e) => e.Mask ? bench.MattePixels
                    : bench.PixelsBySource.TryGetValue(e.Key.SourceId, out long p) ? p : bench.PixelsBySource[bench.Screen.SourceId];
                player.DecodeProbe = e => weak.Wait(Pixels(e) / (weak.DecodeMpxs * 1e6) * Second, ref weak._decodeWaitTicks);
                player.FrameProbe = e =>
                {
                    if (!e.Presented) // a commit, on the decode thread (a present is on the present thread)
                        weak.Wait(Pixels(e) * weak.DownloadNsPerPx / 100.0, ref weak._downloadWaitTicks);
                };
                return weak;
            }

            private void Wait(double ticks, ref long total)
            {
                long t = (long)ticks;
                if (t <= 0)
                    return;
                PreciseWait.For(t);
                Interlocked.Add(ref total, t);
            }
        }

        /// <summary>
        /// A wait of a fraction of a millisecond that costs no CPU. Thread.Sleep cannot do it:
        /// with no one raising the process's timer resolution (nothing in the engine or the test
        /// host does) it rounds every sleep up to the ~15.6 ms system tick, which would charge a
        /// 2 ms simulated decode as 15.6. A high-resolution waitable timer (Windows 10 1803+)
        /// wakes within about half a millisecond; elsewhere this falls back to Thread.Sleep.
        /// </summary>
        private static class PreciseWait
        {
            private const uint CreateWaitableTimerHighResolution = 0x2;
            private const uint TimerAllAccess = 0x1F0003;

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string name, uint flags, uint access);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period, IntPtr completion, IntPtr arg,
                [MarshalAs(UnmanagedType.Bool)] bool resume);

            [DllImport("kernel32.dll")]
            private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

            [DllImport("kernel32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool CloseHandle(IntPtr handle);

            public static void For(long ticks)
            {
                if (OperatingSystem.IsWindows())
                {
                    IntPtr timer = CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess);
                    if (timer != IntPtr.Zero)
                    {
                        try
                        {
                            long due = -ticks; // relative, in 100 ns units — a TimeSpan tick
                            if (SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
                            {
                                WaitForSingleObject(timer, 0xFFFFFFFF);
                                return;
                            }
                        }
                        finally
                        {
                            CloseHandle(timer);
                        }
                    }
                }

                Thread.Sleep(TimeSpan.FromTicks(ticks));
            }
        }

        /// <summary>What Thread.Sleep(1) takes in this process, averaged over 20 — the timer
        /// resolution every millisecond-scale wait of the engine's runs at. Recorded per cell
        /// because the present thread paces with such waits.</summary>
        private static double MeasureSleep1Ms()
        {
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 20; i++)
                Thread.Sleep(1);
            return sw.Elapsed.TotalMilliseconds / 20;
        }

        /// <summary>Deletes a cell's sidecar folder (the cammatte layout's) when the cell ends.</summary>
        private readonly struct SidecarCleanup : IDisposable
        {
            private readonly string _dir;

            public SidecarCleanup(string dir) => _dir = dir;

            public void Dispose()
            {
                if (_dir == null)
                    return;
                try
                {
                    Directory.Delete(_dir, recursive: true);
                }
                catch (IOException)
                {
                    // a file still held open by a decoder that has not let go: left in temp
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        // ---------------------------------------------------------------------------- metrics

        private static double ToMs(long stampDelta) => stampDelta * 1000.0 / Stopwatch.Frequency;

        private static double? Round(double v, int digits) => double.IsNaN(v) || double.IsInfinity(v) ? null : Math.Round(v, digits);

        private static double Percentile(List<double> values, double p)
        {
            if (values.Count == 0)
                return double.NaN;
            var sorted = values.OrderBy(v => v).ToArray();
            double rank = p * (sorted.Length - 1);
            int lo = (int)Math.Floor(rank), hi = (int)Math.Ceiling(rank);
            return sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo);
        }

        /// <summary>The longest wall interval inside [<paramref name="start"/>, <paramref name="end"/>]
        /// with no change, counting from the window's start to the first change and from the last
        /// change to the window's end (a picture frozen to the end is a gap that long).</summary>
        private static double MaxGapMs(List<long> changeStamps, long start, long end)
        {
            long prev = start;
            long max = 0;
            foreach (long c in changeStamps)
            {
                if (c <= start)
                    continue;
                if (c > end)
                    break;
                max = Math.Max(max, c - prev);
                prev = c;
            }

            max = Math.Max(max, end - prev);
            return ToMs(max);
        }

        /// <summary>The wall stamp at which the playhead reached output instant
        /// <paramref name="outTicks"/>, interpolated between samples.</summary>
        private static long StampAtOutput(List<PlayheadSample> samples, long outTicks)
        {
            for (int i = 1; i < samples.Count; i++)
            {
                var a = samples[i - 1];
                var b = samples[i];
                if (b.OutTicks >= outTicks && a.OutTicks <= outTicks && b.OutTicks > a.OutTicks)
                {
                    double f = (outTicks - a.OutTicks) / (double)(b.OutTicks - a.OutTicks);
                    return a.Stamp + (long)((b.Stamp - a.Stamp) * f);
                }
            }

            return outTicks <= (samples.Count > 0 ? samples[0].OutTicks : 0) ? long.MinValue / 2 : long.MaxValue / 2;
        }

        /// <summary>Playhead-to-visible-frame lag in wall ms, sampled every 2 ms of the window:
        /// the playhead interpolated from the samples (the clock is linear between them), the
        /// visible frame being the newest pts change at or before the instant, mapped through the
        /// warp to its own output instant.</summary>
        private static List<double> UniformLagsMs(List<PlayheadSample> playhead, List<Upload> changes,
            CompositionPlayer player, long start, long end, double rate)
        {
            var lags = new List<double>();
            if (playhead.Count < 2)
                return lags;

            long step = Stopwatch.Frequency / 500; // 2 ms
            int pi = 0, ci = -1;
            for (long t = start; t <= end; t += step)
            {
                while (pi + 1 < playhead.Count - 1 && playhead[pi + 1].Stamp <= t)
                    pi++;
                while (ci + 1 < changes.Count && changes[ci + 1].Stamp <= t)
                    ci++;
                if (ci < 0)
                    continue;

                var a = playhead[pi];
                var b = playhead[pi + 1];
                double f = b.Stamp > a.Stamp ? Math.Clamp((t - a.Stamp) / (double)(b.Stamp - a.Stamp), 0, 1) : 0;
                double playOut = a.OutTicks + (b.OutTicks - a.OutTicks) * f;
                long frameOut = player.ToOutputTicks(changes[ci].ProjectTicks);
                lags.Add((playOut - frameOut) / Ms / rate);
            }

            return lags;
        }

        private static void WaitUntilStamp(long stamp)
        {
            // Sleep(1) rather than a spin: on the two-core lowpower host a spinning test thread
            // would steal a decode core. The issue stamps are recorded, so jitter is measured.
            while (Stopwatch.GetTimestamp() < stamp)
                Thread.Sleep(1);
        }

        // ----------------------------------------------------------------------------- config

        private sealed class BenchConfig
        {
            public string Dir { get; init; }
            public string OutPath { get; init; }
            public string Mode { get; init; }
            public Regex[] ClipPatterns { get; init; }
            public HashSet<string> Scenarios { get; init; }
            public double MaxSeconds { get; init; }
            public int? MaxPresentFps { get; init; }
            public string Layout { get; init; }
            public string CamPath { get; init; }
            /// <summary>weak mode only (else 0): the simulated GPU's decode pixel rate, Mpx/s,
            /// and download cost, ns per pixel.</summary>
            public double WeakDecodeMpxs { get; init; }
            public double WeakDownloadNsPerPx { get; init; }

            public bool Hardware => Mode is "hw" or "hwlowpower" or "weak";
            public bool Weak => Mode == "weak";

            /// <summary>The MaxPresentFps the cell ran with: the override, else the option's
            /// default.</summary>
            public double EffectiveMaxPresentFps => OpenOptions().MaxPresentFps;

            public static BenchConfig FromEnvironment()
            {
                string mode = (Env("PRISC_PREVIEW_BENCH_MODE") ?? "hw").Trim().ToLowerInvariant();
                if (mode is not ("hw" or "sw" or "lowpower" or "hwlowpower" or "weak"))
                    throw new InvalidOperationException($"PRISC_PREVIEW_BENCH_MODE must be hw, sw, lowpower, hwlowpower or weak (got '{mode}').");

                if (mode is "lowpower" or "hwlowpower" or "weak")
                    ApplyLowPowerAffinity();

                string layout = (Env("PRISC_PREVIEW_BENCH_LAYOUT") ?? "single").Trim().ToLowerInvariant();
                if (layout is not ("single" or "cam" or "cammatte"))
                    throw new InvalidOperationException($"PRISC_PREVIEW_BENCH_LAYOUT must be single, cam or cammatte (got '{layout}').");
                string dir = Env("PRISC_PREVIEW_BENCH_DIR");
                string cam = Env("PRISC_PREVIEW_BENCH_CAM");
                cam = string.IsNullOrWhiteSpace(cam) ? System.IO.Path.Combine(dir, "h720_30fps.mp4") : cam.Trim();

                string clips = Env("PRISC_PREVIEW_BENCH_CLIPS");
                string scenarios = Env("PRISC_PREVIEW_BENCH_SCENARIOS");
                return new BenchConfig
                {
                    Dir = dir,
                    Layout = layout,
                    CamPath = cam,
                    WeakDecodeMpxs = mode == "weak" ? EnvDouble("PRISC_PREVIEW_BENCH_WEAK_DECODE_MPXS", 500) : 0,
                    WeakDownloadNsPerPx = mode == "weak" ? EnvDouble("PRISC_PREVIEW_BENCH_WEAK_DL_NSPX", 1.5) : 0,
                    OutPath = Env("PRISC_PREVIEW_BENCH_OUT"),
                    Mode = mode,
                    ClipPatterns = (string.IsNullOrWhiteSpace(clips) ? "*" : clips)
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(WildcardRegex).ToArray(),
                    Scenarios = string.IsNullOrWhiteSpace(scenarios)
                        ? null
                        : new HashSet<string>(scenarios.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                            StringComparer.OrdinalIgnoreCase),
                    MaxSeconds = double.TryParse(Env("PRISC_PREVIEW_BENCH_MAXSEC"), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double cap) && cap > 0 ? cap : 10,
                    MaxPresentFps = int.TryParse(Env("PRISC_PREVIEW_BENCH_MAXFPS"), out int fps) && fps > 0 ? fps : null,
                };
            }

            private static double EnvDouble(string name, double fallback) =>
                double.TryParse(Env(name), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double v) && v > 0 ? v : fallback;

            /// <summary>Two logical cores for the whole test host, before any decoder opens:
            /// FFmpeg's automatic thread count reads the process affinity mask, and every thread
            /// of ours (present, demux, mix, the probe) competes for the same two cores, as on a
            /// low-powered laptop.</summary>
            private static void ApplyLowPowerAffinity()
            {
                string hex = Env("PRISC_PREVIEW_BENCH_AFFINITY");
                long mask = !string.IsNullOrWhiteSpace(hex)
                    ? Convert.ToInt64(hex.Trim().Replace("0x", "", StringComparison.OrdinalIgnoreCase), 16)
                    : 0x3;
                if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
                    Process.GetCurrentProcess().ProcessorAffinity = new IntPtr(mask);
            }

            public bool WantsScenario(string s) => Scenarios == null || Scenarios.Contains(s);

            public VideoOpenOptions OpenOptions(string sidecarDir = null)
            {
                var options = new VideoOpenOptions
                {
                    SidecarCacheDir = sidecarDir,
                    MaxPresentHeight = 1080, // the editor's value
                    EnableHardwareDecode = Hardware,
                    CreateAudioOutput = () => new SilentAudioOutput(),
                };
                if (MaxPresentFps is { } fps)
                    options.MaxPresentFps = fps;
                return options;
            }

            public IEnumerable<ClipInfo> Clips()
            {
                var files = Directory.GetFiles(Dir, "*.mp4").OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
                foreach (var f in files)
                {
                    string name = Path.GetFileNameWithoutExtension(f);
                    if (ClipPatterns.Any(r => r.IsMatch(name)))
                        yield return ClipInfo.Probe(f);
                }
            }

            private static Regex WildcardRegex(string pattern) =>
                new Regex("^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        // ------------------------------------------------------------------------------- clips

        private sealed class ClipInfo
        {
            public string Path { get; init; }
            public string Name { get; init; }
            public int Width { get; init; }
            public int Height { get; init; }
            public double Fps { get; init; }
            /// <summary>Keyframe pts in source ticks, ascending.</summary>
            public long[] Keyframes { get; init; }
            public double GopSeconds { get; init; }

            public static ClipInfo Probe(string path)
            {
                var probe = MediaProbe.ProbeDetailed(path);
                var v = probe.VideoStreams[0];
                double fps = v.AvgFrameRateDen != 0 && v.AvgFrameRateNum > 0
                    ? v.AvgFrameRateNum / (double)v.AvgFrameRateDen
                    : v.RFrameRateNum / (double)Math.Max(1, v.RFrameRateDen);
                var keys = ReadKeyframes(path, v.StreamIndex);
                var gaps = keys.Zip(keys.Skip(1), (a, b) => (b - a) / (double)Second).OrderBy(g => g).ToArray();
                return new ClipInfo
                {
                    Path = path,
                    Name = System.IO.Path.GetFileNameWithoutExtension(path),
                    Width = v.Width,
                    Height = v.Height,
                    Fps = fps,
                    Keyframes = keys,
                    GopSeconds = gaps.Length > 0 ? gaps[gaps.Length / 2] : probe.DurationTicks / (double)Second,
                };
            }

            public long KeyframeAtOrBefore(long src)
            {
                long best = Keyframes.Length > 0 ? Keyframes[0] : 0;
                foreach (long k in Keyframes)
                {
                    if (k > src)
                        break;
                    best = k;
                }

                return best;
            }

            /// <summary>Two frames before the last keyframe that still leaves a whole GOP inside
            /// the clip's first 90%: the exact seek that decodes the furthest forward.</summary>
            public long LateGopTarget(ScreenItem item, long frameDur)
            {
                long limitSrc = item.SourceIn(item.TimelineStart + (long)(item.DurationTicks * 0.9));
                long chosen = -1;
                for (int i = 1; i < Keyframes.Length; i++)
                {
                    if (Keyframes[i] <= limitSrc)
                        chosen = Keyframes[i];
                }

                long src = chosen > 0 ? chosen - 2 * frameDur : item.SourceIn(item.TimelineStart + item.DurationTicks / 2);
                return item.TimelineStart + (src - item.SourceInTicks);
            }

            /// <summary>Raw stream pts, like the frames the playback worker stamps (it does not
            /// subtract the stream's start_time either).</summary>
            private static unsafe long[] ReadKeyframes(string path, int streamIndex)
            {
                AVFormatContext* fmt = null;
                if (ffmpeg.avformat_open_input(&fmt, path, null, null) < 0)
                    return Array.Empty<long>();
                AVPacket* pkt = ffmpeg.av_packet_alloc();
                try
                {
                    if (ffmpeg.avformat_find_stream_info(fmt, null) < 0)
                        return Array.Empty<long>();
                    var tb = fmt->streams[streamIndex]->time_base;
                    var keys = new List<long>();
                    while (ffmpeg.av_read_frame(fmt, pkt) >= 0)
                    {
                        if (pkt->stream_index == streamIndex && (pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0)
                        {
                            long ts = pkt->pts != ffmpeg.AV_NOPTS_VALUE ? pkt->pts : pkt->dts;
                            if (ts != ffmpeg.AV_NOPTS_VALUE)
                                keys.Add((long)(ts * (double)tb.num / tb.den * Second));
                        }

                        ffmpeg.av_packet_unref(pkt);
                    }

                    keys.Sort();
                    return keys.ToArray();
                }
                finally
                {
                    ffmpeg.av_packet_free(&pkt);
                    ffmpeg.avformat_close_input(&fmt);
                }
            }
        }
    }
}
