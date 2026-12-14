using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Prisc.VideoSDK.Model;
using Prisc.VideoSDK.Playback;
using Xunit;
using H = Prisc.VideoSDK.Tests.HighFrameRatePlaybackTests;

namespace Prisc.VideoSDK.Tests
{
    /// <summary>The governor's playback tests run alone, after the parallel rest of the suite.
    /// Some of them assert that a decoder many times faster than realtime is NOT read as
    /// overloaded (a seek's landing lag, a gap) with the shipping lag thresholds live — true of a
    /// 320x180 software decode on any machine, but not of one whose cores the rest of the suite
    /// is saturating: on a 2-core host the full parallel suite starved the decoder past the
    /// 250 ms skim threshold for real, and the governor rightly skimmed (1 failure in a full run
    /// pinned to two cores; 0 in three runs of the class alone on the same two cores).</summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class DecodeGovernorPlaybackCollection
    {
        public const string Name = "Decode governor playback";
    }

    // GitHub #187, headless: the decode governor's tiers on a real decoder, forced by injected
    // thresholds so the test does not depend on how fast the machine decodes. The fixture is keyed
    // every half second and carries x264's non-reference B-frames (a third of its frames), so
    // both tiers really thin it. Every timing bound is generous: a CI runner has 2-4 slow cores.
    [Collection(DecodeGovernorPlaybackCollection.Name)]
    public class DecodeGovernorPlaybackTests : IClassFixture<HighFrameRateClips>
    {
        private const long Second = TimeSpan.TicksPerSecond;
        private const long Ms = TimeSpan.TicksPerMillisecond;
        private const int Fps = 60, Seconds = 4, Gop = 30;

        private readonly HighFrameRateClips _clips;

        public DecodeGovernorPlaybackTests(HighFrameRateClips clips) => _clips = clips;

        private static void RequireFFmpeg() =>
            Assert.SkipUnless(TestFFmpeg.Available, TestFFmpeg.SkipReason);

        private sealed class Run
        {
            public readonly ConcurrentQueue<CompositionPlayer.PipeFrameEvent> Events = new ConcurrentQueue<CompositionPlayer.PipeFrameEvent>();

            /// <summary>Playhead minus the presented frame's pts, at each present (project ticks;
            /// the project plays the file 1:1 from 0, so pts are project time).</summary>
            public readonly ConcurrentQueue<long> PresentLag = new ConcurrentQueue<long>();

            /// <summary>Per lone keyframe decode: the key packet's pts, and the newest frame it got
            /// out of the decoder.</summary>
            public readonly ConcurrentQueue<(long Key, long Newest)> KeyOnlyDecodes = new ConcurrentQueue<(long, long)>();
            public int MaxTier;
            public bool? Hardware;
            public long PlayStamp, EndStamp;
        }

        /// <summary>Opens the fixture under <paramref name="settings"/>, plays it to the end while
        /// polling statistics, and returns what was observed. Null when hardware decoding was
        /// asked for and did not open (the caller skips).</summary>
        private async Task<Run> PlayGoverned(DecodeGovernorSettings settings, bool hardware)
        {
            var run = new Run();
            var (project, _, _) = H.ClipProject(_clips.ShortGopClip(Fps, Seconds, Gop), Fps, Seconds);
            var player = new CompositionPlayer { GovernorSettings = settings };
            player.KeyOnlyProbe = (key, newest) => run.KeyOnlyDecodes.Enqueue((key, newest));
            player.FrameProbe = e =>
            {
                run.Events.Enqueue(e);
                if (e.Presented && !e.Mask && player.State == PlayerState.Playing)
                    run.PresentLag.Enqueue(player.Position.Ticks - e.PtsTicks);
            };

            using (player)
            {
                await player.OpenAsync(project, new VideoOpenOptions { EnableHardwareDecode = hardware, MaxPresentFps = 60 });
                Assert.True(H.WaitUntil(() => run.Events.Any(e => e.Presented), 10000), "no first frame after open");
                player.GetStatistics(); // start a fresh interval
                run.Hardware = player.GetStatistics().Video.FirstOrDefault()?.IsHardware;
                if (hardware && run.Hardware != true)
                    return null;

                using var stop = new CancellationTokenSource();
                var poll = Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        foreach (var v in player.GetStatistics().Video)
                            run.MaxTier = Math.Max(run.MaxTier, v.GovernorTier);
                        await Task.Delay(50);
                    }
                });

                run.PlayStamp = await H.PlayToEnd(player, 20000);
                run.EndStamp = Stopwatch.GetTimestamp();
                stop.Cancel();
                await poll;
            }

            return run;
        }

        private static long[] CommittedWhilePlaying(Run run)
            => run.Events.Where(e => !e.Presented && !e.Mask && e.Stamp > run.PlayStamp)
                .Select(e => e.PtsTicks).Distinct().OrderBy(p => p).ToArray();

        private static double P95(ConcurrentQueue<long> lags)
        {
            var sorted = lags.OrderBy(x => x).ToArray();
            return sorted.Length == 0 ? 0 : sorted[(int)(sorted.Length * 0.95)] / (double)Ms;
        }

        private static long StampMs(long ms) => ms * Stopwatch.Frequency / 1000;

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Skipping_non_reference_frames_keeps_the_picture_moving_on_time(bool hardware)
        {
            RequireFFmpeg();

            // a rate factor of 0: any source rate is "three times the presentation rate", and no
            // rate is ever low enough to leave — non-reference skipping all the way through
            // (and no lag ever enough to skim keyframes, should a slow runner stall for a moment)
            var settings = new DecodeGovernorSettings { SkipRateFactor = 0, SkipExitRateFactor = 0, KeyOnlyEnterLagTicks = long.MaxValue };
            var run = await PlayGoverned(settings, hardware);
            Assert.SkipWhen(run == null, "D3D11VA/VideoToolbox decoding is not available here");

            Assert.Equal((int)DecodeTier.SkipNonReference, run.MaxTier);

            // the decoder really skipped: a 60 fps clip on a 60 Hz grid keeps every decoded frame,
            // and about a third of these are non-reference B-frames
            long[] committed = CommittedWhilePlaying(run);
            long first = committed.FirstOrDefault(), last = committed.LastOrDefault();
            int span = (int)Math.Round((last - first) / (double)(Second / Fps)) + 1;
            Assert.True(span > Fps * Seconds / 2, $"only {span} frames of source played");
            Assert.InRange(committed.Length, span / 2, span * 85 / 100);

            // and the picture kept up: no freeze, presents on time
            double gap = H.MaxPresentGapMs(run.Events, run.PlayStamp + StampMs(300), run.EndStamp - StampMs(50));
            Assert.True(gap < 400, $"the picture froze for {gap:F0} ms");
            Assert.True(P95(run.PresentLag) < 150, $"presents ran {P95(run.PresentLag):F0} ms late (p95)");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_keyframe_skim_decodes_each_keyframe_alone_and_presents_it_promptly(bool hardware)
        {
            RequireFFmpeg();

            var settings = new DecodeGovernorSettings { ForcedTier = DecodeTier.KeyframesOnly };
            var run = await PlayGoverned(settings, hardware);
            Assert.SkipWhen(run == null, "D3D11VA/VideoToolbox decoding is not available here");

            Assert.Equal((int)DecodeTier.KeyframesOnly, run.MaxTier);

            // every lone keyframe decode put that keyframe's own picture out at once. A
            // frame-threaded software decoder holds a frame per thread in flight: without the
            // drain, a keyframe sent now came out only several keyframes later (and a fresh decoder
            // fed nothing but keyframes put out nothing until end of file)
            var decodes = run.KeyOnlyDecodes.ToArray();
            Assert.True(decodes.Length >= 4, $"only {decodes.Length} keyframes decoded alone");
            Assert.All(decodes, d => Assert.True(Math.Abs(d.Newest - d.Key) <= Ms,
                $"a lone keyframe decode of {d.Key} put out {d.Newest} as its newest frame: " +
                string.Join(",", decodes.Select(x => $"{x.Key}->{x.Newest}"))));

            // only keyframes reached the queue while skimming: frames half a second apart (x264's
            // scene cuts may add a keyframe in between, never a run of consecutive frames). The
            // first drain also releases what the paused decoder still had in flight right after
            // the start (a frame per thread), so count from a second in
            long[] committed = CommittedWhilePlaying(run).Where(p => p >= Second).ToArray();
            int keys = (Seconds - 1) * Fps / Gop;
            Assert.True(committed.Length >= keys - 1, $"only {committed.Length} keyframes committed: [{string.Join(",", committed)}]");
            Assert.True(committed.Length <= keys * 2 + 2, $"{committed.Length} frames committed — not a skim: [{string.Join(",", committed)}]");

            // a skim holds each keyframe for a GOP of wall time, but never freezes past that, and
            // each keyframe is shown when due
            double gopMs = Gop * 1000.0 / Fps;
            double gap = H.MaxPresentGapMs(run.Events, run.PlayStamp + StampMs(300), run.EndStamp - StampMs(50));
            Assert.True(gap < gopMs + 400, $"the picture froze for {gap:F0} ms (GOP {gopMs:F0} ms)");
            Assert.True(P95(run.PresentLag) < 150, $"keyframes were presented {P95(run.PresentLag):F0} ms late (p95)");
        }

        [Fact]
        public async Task A_frame_step_after_a_skim_lands_on_the_next_source_frame()
        {
            RequireFFmpeg();

            // the queue after a keyframe skim holds frames half a second apart: a step must re-prime
            // (exact seek at the playhead) rather than jump to the next queued keyframe
            var (project, _, _) = H.ClipProject(_clips.ShortGopClip(Fps, Seconds, Gop), Fps, Seconds);
            var events = new ConcurrentQueue<CompositionPlayer.PipeFrameEvent>();
            var player = new CompositionPlayer
            {
                GovernorSettings = new DecodeGovernorSettings { ForcedTier = DecodeTier.KeyframesOnly },
                FrameProbe = events.Enqueue,
            };
            using (player)
            {
                await player.OpenAsync(project, new VideoOpenOptions { EnableHardwareDecode = false, MaxPresentFps = 60 });
                Assert.True(H.WaitUntil(() => events.Any(e => e.Presented), 10000), "no first frame after open");

                player.Play();
                Assert.True(H.WaitUntil(() => player.Position.Ticks >= Second + Second / 4, 10000), "playback never reached 1.25 s");
                player.Pause();
                Thread.Sleep(200);

                long LastPresented(int back)
                {
                    var p = events.Where(e => e.Presented && !e.Mask).ToArray();
                    return p.Length >= back ? p[^back].PtsTicks : long.MinValue;
                }

                await player.StepFrameAsync(1);
                Assert.True(H.WaitUntil(() => player.Position.Ticks == LastPresented(1), 5000),
                    $"the step never settled: position {player.Position.Ticks}, last presented {LastPresented(1)}");
                long frame = Second / Fps;
                Assert.InRange(LastPresented(1) - LastPresented(2), frame - Ms, frame + Ms);
            }
        }

        // ------------------------------------------------------------- the present rule, ungoverned

        [Fact]
        public async Task A_decoder_slower_than_the_clock_keeps_presenting_late_frames()
        {
            RequireFFmpeg();

            // the #187 freeze itself: decoding permanently behind the clock (here, every commit
            // stalls the decode thread 25 ms — 40 frames a second against the 60 needed), nothing
            // governing it. Dropping every late frame then dropped every frame, and the picture
            // held for the rest of playback. A late frame goes only for a newer one that is due
            var (project, _, _) = H.ClipProject(_clips.ShortGopClip(Fps, Seconds, Gop), Fps, Seconds);
            var events = new ConcurrentQueue<CompositionPlayer.PipeFrameEvent>();
            var player = new CompositionPlayer { GovernorSettings = null };
            player.FrameProbe = e =>
            {
                events.Enqueue(e);
                if (!e.Presented && player.State == PlayerState.Playing)
                    Thread.Sleep(25);
            };

            using (player)
            {
                await player.OpenAsync(project, new VideoOpenOptions { EnableHardwareDecode = false, MaxPresentFps = 60 });
                Assert.True(H.WaitUntil(() => events.Any(e => e.Presented), 10000), "no first frame after open");

                long playStamp = await H.PlayToEnd(player, 20000);
                long endStamp = Stopwatch.GetTimestamp();

                long from = playStamp + StampMs(300), to = endStamp - StampMs(50);
                int presented = events.Count(e => e.Presented && !e.Mask && e.Stamp > from && e.Stamp <= to);
                Assert.True(presented >= 40, $"only {presented} frames presented by a decoder 40 fps short of nothing");
                double gap = H.MaxPresentGapMs(events, from, to);
                Assert.True(gap < 400, $"the picture froze for {gap:F0} ms");
            }
        }

        // ------------------------------------------------------------------ the rate trigger, live

        [Fact]
        public async Task A_fast_speed_item_engages_non_reference_skipping_through_the_real_mapping()
        {
            RequireFFmpeg();

            // R = 60 fps x 4 (the item's speed, read off the decoded frames' clock mapping and
            // capped by the speed the player knows is in effect at the playhead) = 240, past
            // three times the 60 Hz grid: tier 1 inside the item, full decoding in the 1x stretch
            // after it. The lag triggers are off and the dwell short, so what decides is the rate
            const int seconds = 8;
            long itemStart = Second, itemEnd = 5 * Second;
            var (project, _, _) = H.ClipProject(_clips.ShortGopClip(Fps, seconds, Gop), Fps, seconds);
            H.AddSpeedItem(project, itemStart, itemEnd - itemStart, 4.0);
            var settings = new DecodeGovernorSettings
            {
                SkipEnterLagTicks = long.MaxValue,
                KeyOnlyEnterLagTicks = long.MaxValue,
                SkipExitLagTicks = 10 * Second,
                SkipMinDwellTicks = 100 * Ms,
                SkipMaxDwellTicks = 100 * Ms,
            };

            var samples = new ConcurrentQueue<(long Position, int Tier)>();
            var player = new CompositionPlayer { GovernorSettings = settings };
            using (player)
            {
                await player.OpenAsync(project, new VideoOpenOptions { EnableHardwareDecode = false, MaxPresentFps = 60 });
                Assert.True(H.WaitUntil(() => player.Position.Ticks == 0 && player.State == PlayerState.Paused, 10000), "never opened");
                Thread.Sleep(200);
                player.GetStatistics();

                using var stop = new CancellationTokenSource();
                var poll = Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        await Task.Delay(20);
                        int tier = player.GetStatistics().Video.Max(v => v.GovernorTier);
                        samples.Enqueue((player.Position.Ticks, tier));
                    }
                });

                await H.PlayToEnd(player, 20000);
                stop.Cancel();
                await poll;
            }

            string trace = string.Join(" ", samples.Select(x => $"{x.Position / Ms}:{x.Tier}"));
            Assert.True(samples.Any(x => x.Position > itemStart + Second / 2 && x.Position < itemEnd && x.Tier == 1),
                $"never skipped inside the 4x item: {trace}");
            Assert.True(samples.Where(x => x.Position < itemStart - 200 * Ms).All(x => x.Tier == 0),
                $"skipped before the item: {trace}");
            var after = samples.Where(x => x.Position > itemEnd + Second && x.Position < seconds * Second - 100 * Ms).ToArray();
            Assert.True(after.Length > 0 && after.All(x => x.Tier == 0), $"still skipping in the 1x stretch after the item: {trace}");
        }

        // ------------------------------------------------------------------ landings and gaps

        /// <summary>
        /// A seek taken while playing — the user's (<c>"seek"</c>), or a cut seam's hop
        /// (<c>"seam"</c>) — whose landing is held up 400 ms (the decode thread stalls on the
        /// landing frame, as an exact seek late in a GOP of heavy footage does on a slow machine).
        /// The clock ran on meanwhile, so decoding resumes 400 ms behind: past the 250 ms skim
        /// trigger, on a decoder that is many times faster than realtime. That lag is the
        /// landing's, not overload: reading it as overload skimmed keyframes and held the
        /// landing frame until the next keyframe, after every cut. No tier, nothing skipped.
        /// </summary>
        [Theory]
        [InlineData("seek")]
        [InlineData("seam")]
        public async Task A_late_seek_landing_while_playing_is_not_read_as_overload(string kind)
        {
            RequireFFmpeg();

            const int seconds = 8;
            string path = _clips.ShortGopClip(Fps, seconds, Gop);
            Project project;
            long landingSrc;
            if (kind == "seek")
            {
                (project, _, _) = H.ClipProject(path, Fps, seconds);
                landingSrc = 5 * Second + Second / 4; // mid-GOP
            }
            else
            {
                // clip A plays source 0-2 s at 0-2 s; clip B source 3.25-7.25 s at 2-6 s: a cut,
                // so the playhead crossing 2 s hops the pipe to 3.25 s, mid-GOP
                Item b;
                (project, _, b) = H.ClipProject(path, Fps, seconds);
                var a = new Item
                {
                    Id = Guid.NewGuid(), TrackId = b.TrackId, TimelineStartTicks = 0, DurationTicks = 2 * Second,
                    Content = new MediaContent { SourceId = ((MediaContent)b.Content).SourceId, StreamIndex = 0 },
                };
                landingSrc = 3 * Second + Second / 4;
                b.TimelineStartTicks = 2 * Second;
                b.DurationTicks = 4 * Second;
                ((MediaContent)b.Content).SourceInTicks = landingSrc;
                project.Items.Add(a);
            }

            int armed = 0, fired = 0;
            long firedStamp = 0;
            var player = new CompositionPlayer { GovernorSettings = DecodeGovernorSettings.Default };
            player.FrameProbe = e =>
            {
                if (!e.Presented && !e.Mask && Volatile.Read(ref armed) == 1 && e.PtsTicks >= landingSrc - Ms
                    && Interlocked.Exchange(ref fired, 1) == 0)
                {
                    Volatile.Write(ref firedStamp, Stopwatch.GetTimestamp());
                    Thread.Sleep(400);
                }
            };

            int maxTier = 0;
            long skipped = 0;
            using (player)
            {
                await player.OpenAsync(project, new VideoOpenOptions { EnableHardwareDecode = false, MaxPresentFps = 60 });
                Assert.True(H.WaitUntil(() => player.State == PlayerState.Paused, 10000), "never opened");
                Thread.Sleep(200);

                using var stop = new CancellationTokenSource();
                var poll = Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        await Task.Delay(20);
                        foreach (var v in player.GetStatistics().Video)
                        {
                            if (Volatile.Read(ref fired) == 1)
                            {
                                maxTier = Math.Max(maxTier, v.GovernorTier);
                                skipped += v.PacketsSkippedInInterval;
                            }
                        }
                    }
                });

                Volatile.Write(ref armed, 1);
                player.Play();
                if (kind == "seek")
                {
                    Assert.True(H.WaitUntil(() => player.Position.Ticks >= Second, 10000), "playback never reached 1 s");
                    _ = player.SeekAsync(new TimeSpan(landingSrc), SeekMode.Exact);
                }

                Assert.True(H.WaitUntil(() => Volatile.Read(ref fired) == 1, 10000), "the seek never landed");
                // two seconds of playback after the landing: the decoder works the lag off
                Assert.True(H.WaitUntil(() => H.WallMs(Stopwatch.GetTimestamp() - Volatile.Read(ref firedStamp)) > 2000
                                              || player.State == PlayerState.Ended, 10000));
                player.Pause();
                stop.Cancel();
                await poll;
            }

            Assert.True(skipped == 0, $"{skipped} packets skipped after the landing (tier {maxTier})");
            Assert.True(maxTier == 0, $"tier {maxTier} after the landing");
        }

        [Fact]
        public async Task A_gap_between_clips_never_skims_away_the_next_clips_first_frames()
        {
            RequireFFmpeg();

            // lane 0, one source: clip A at 0-1 s, clip B at 6.25-8 s, both at source = timeline —
            // the same offset, so entering B is no seam and nothing re-seeks. Through the gap the
            // decoder runs on, every frame pinned to the instant A ends, which the playhead leaves
            // behind. Read as the decoder's position that grew into a lag, the governor skimmed
            // keyframes through the gap — past B's in-point, mid-GOP, to its next keyframe — and B
            // opened frozen on that keyframe. The thresholds make any growing lag skim at once
            const int seconds = 8;
            long bIn = 6 * Second + Second / 4;
            var (project, _, b) = H.ClipProject(_clips.ShortGopClip(Fps, seconds, Gop), Fps, seconds);
            project.Items.Add(new Item
            {
                Id = Guid.NewGuid(), TrackId = b.TrackId, TimelineStartTicks = 0, DurationTicks = Second,
                Content = new MediaContent { SourceId = ((MediaContent)b.Content).SourceId, StreamIndex = 0 },
            });
            b.TimelineStartTicks = bIn;
            b.DurationTicks = seconds * Second - bIn;
            ((MediaContent)b.Content).SourceInTicks = bIn;

            var settings = new DecodeGovernorSettings
            {
                KeyOnlyEnterLagTicks = Ms,
                KeyOnlyReentryMarginTicks = 0,
                KeyOnlyReentryGraceTicks = 0,
                KeyOnlyMaxHoldTicks = long.MaxValue / 4,
                SkipEnterLagTicks = long.MaxValue,
            };
            var events = new ConcurrentQueue<CompositionPlayer.PipeFrameEvent>();
            using var player = new CompositionPlayer { GovernorSettings = settings, FrameProbe = events.Enqueue };
            await player.OpenAsync(project, new VideoOpenOptions { EnableHardwareDecode = false, MaxPresentFps = 60 });
            Assert.True(H.WaitUntil(() => events.Any(e => e.Presented), 10000), "no first frame after open");

            await H.PlayToEnd(player, 20000);
            var firstInB = events.Where(e => e.Presented && !e.Mask && e.PtsTicks >= bIn - Ms).Select(e => (long?)e.PtsTicks).FirstOrDefault();
            Assert.True(firstInB.HasValue && Math.Abs(firstInB.Value - bIn) <= Ms,
                $"clip B opened on source {firstInB}, its in-point is {bIn}");
        }

        // ---------------------------------------------------------------------- stopping thinned

        [Fact]
        public async Task Pausing_a_skim_lands_the_frame_at_the_playhead()
        {
            RequireFFmpeg();

            // the last keyframe of a skim can be up to a GOP behind the playhead; paused, that
            // stale picture stayed up under an exact cursor and readout until the next seek
            var (project, _, _) = H.ClipProject(_clips.ShortGopClip(Fps, Seconds, Gop), Fps, Seconds);
            var events = new ConcurrentQueue<CompositionPlayer.PipeFrameEvent>();
            using var player = new CompositionPlayer
            {
                GovernorSettings = new DecodeGovernorSettings { ForcedTier = DecodeTier.KeyframesOnly },
                FrameProbe = events.Enqueue,
            };
            await player.OpenAsync(project, new VideoOpenOptions { EnableHardwareDecode = false, MaxPresentFps = 60 });
            Assert.True(H.WaitUntil(() => events.Any(e => e.Presented), 10000), "no first frame after open");

            player.Play();
            Assert.True(H.WaitUntil(() => player.Position.Ticks >= Second + Second / 3, 10000), "playback never reached 1.33 s");
            player.Pause();

            long frame = Second / Fps;
            long Up() => events.Where(e => e.Presented && !e.Mask).Select(e => e.PtsTicks).LastOrDefault();
            bool Landed() => Up() <= player.Position.Ticks && player.Position.Ticks - Up() < frame + Ms;
            Assert.True(H.WaitUntil(Landed, 5000), $"paused at {player.Position.Ticks}, the picture up is {Up()}");
            Assert.Equal(PlayerState.Paused, player.State);
        }

        [Fact]
        public async Task Ending_a_skim_lands_the_last_frame()
        {
            RequireFFmpeg();

            var (project, _, _) = H.ClipProject(_clips.ShortGopClip(Fps, Seconds, Gop), Fps, Seconds);
            var events = new ConcurrentQueue<CompositionPlayer.PipeFrameEvent>();
            using var player = new CompositionPlayer
            {
                GovernorSettings = new DecodeGovernorSettings { ForcedTier = DecodeTier.KeyframesOnly },
                FrameProbe = events.Enqueue,
            };
            await player.OpenAsync(project, new VideoOpenOptions { EnableHardwareDecode = false, MaxPresentFps = 60 });
            Assert.True(H.WaitUntil(() => events.Any(e => e.Presented), 10000), "no first frame after open");

            await H.PlayToEnd(player, 20000);
            long lastFrame = (long)((Fps * Seconds - 1) / (double)Fps * Second);
            long Up() => events.Where(e => e.Presented && !e.Mask).Select(e => e.PtsTicks).LastOrDefault();
            Assert.True(H.WaitUntil(() => Math.Abs(Up() - lastFrame) <= Ms, 5000),
                $"ended on {Up()}, the last frame is {lastFrame}");
            Assert.Equal(PlayerState.Ended, player.State); // the re-prime keeps it ended
        }

        // ---------------------------------------------------------------- a skim's hold, bounded

        [Fact]
        public async Task A_slow_decoder_on_a_single_keyframe_stream_keeps_the_picture_moving()
        {
            RequireFFmpeg();

            // one keyframe in the whole clip (a 10 s GOP, smooth content x264 finds no scene cut
            // in), and a decoder that cannot keep up even skipping non-reference frames (each
            // commit stalls it 60 ms). A skim here could only end at end of file: it dropped every
            // packet after it and froze the picture for the rest of the clip. With no second
            // keyframe the hold cannot be bounded, so there is no skim — tier 1, late but moving
            const int seconds = 6;
            string path = _clips.ShortGopClip(Fps, seconds, 600, smooth: true);
            var keys = ExactSeekDecodeTests.KeyframeDecodeWindows(path);
            Assert.True(keys.Count == 1, $"the fixture has keyframes at {string.Join(",", keys.Select(k => k.Pts))}");
            var (project, _, _) = H.ClipProject(path, Fps, seconds);
            var events = new ConcurrentQueue<CompositionPlayer.PipeFrameEvent>();
            var player = new CompositionPlayer { GovernorSettings = DecodeGovernorSettings.Default };
            player.FrameProbe = e =>
            {
                events.Enqueue(e);
                if (!e.Presented && player.State == PlayerState.Playing)
                    Thread.Sleep(60);
            };

            int maxTier = 0;
            using (player)
            {
                await player.OpenAsync(project, new VideoOpenOptions { EnableHardwareDecode = false, MaxPresentFps = 60 });
                Assert.True(H.WaitUntil(() => events.Any(e => e.Presented), 10000), "no first frame after open");

                using var stop = new CancellationTokenSource();
                var poll = Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        await Task.Delay(30);
                        foreach (var v in player.GetStatistics().Video)
                            maxTier = Math.Max(maxTier, v.GovernorTier);
                    }
                });

                long playStamp = await H.PlayToEnd(player, 30000);
                long endStamp = Stopwatch.GetTimestamp();
                stop.Cancel();
                await poll;

                double gap = H.MaxPresentGapMs(events, playStamp + StampMs(300), endStamp - StampMs(50));
                Assert.True(gap < 500, $"the picture froze for {gap:F0} ms (tier {maxTier})");
                // the lag, measured off the frames the decoder puts out, did call for thinning
                Assert.True(maxTier == (int)DecodeTier.SkipNonReference,
                    maxTier > 1 ? "skimmed a stream with one keyframe" : "a decoder falling behind for good never skipped");
            }
        }

        // ---------------------------------------------------------------------- the GOP-tail cut

        /// <summary>Plays the half-second-GOP fixture on a decoder held to some 35 frames a second
        /// (every commit stalls it 25 ms, a little more as the OS sleeps) against the 60 it needs,
        /// with every governor trigger off
        /// but the GOP-tail cut — and that too when <paramref name="cut"/> is false, so nothing
        /// thins at all. Returns the playhead's lead over each presented frame (ms), every packet
        /// the decode loop sent or dropped, and the highest tier seen.</summary>
        private async Task<(List<double> LagMs, List<(long Pts, bool Key, bool Sent)> Packets, int MaxTier)> PlaySlowDecoder(bool cut)
        {
            var (project, _, _) = H.ClipProject(_clips.ShortGopClip(Fps, Seconds, Gop, smooth: true), Fps, Seconds);
            var settings = new DecodeGovernorSettings
            {
                SkipRateFactor = double.PositiveInfinity,
                SkipEnterLagTicks = long.MaxValue,
                KeyOnlyEnterLagTicks = long.MaxValue,
                KeyCutMinLagTicks = cut ? DecodeGovernorSettings.Default.KeyCutMinLagTicks : long.MaxValue,
            };
            var lags = new ConcurrentQueue<double>();
            var packets = new ConcurrentQueue<(long, bool, bool)>();
            int maxTier = 0;
            bool playing = false;
            var player = new CompositionPlayer { GovernorSettings = settings };
            player.FrameProbe = e =>
            {
                if (e.Mask || !Volatile.Read(ref playing))
                    return;
                if (e.Presented)
                    lags.Enqueue((player.Position.Ticks - e.PtsTicks) / (double)Ms);
                else
                    Thread.Sleep(25);
            };
            player.PacketProbe = (pts, key, sent) =>
            {
                if (Volatile.Read(ref playing))
                    packets.Enqueue((pts, key, sent));
            };

            using (player)
            {
                await player.OpenAsync(project, new VideoOpenOptions { EnableHardwareDecode = false, MaxPresentFps = 60 });
                Assert.True(H.WaitUntil(() => player.State == PlayerState.Paused, 10000), "never opened");
                Thread.Sleep(200);

                using var stop = new CancellationTokenSource();
                var poll = Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        await Task.Delay(30);
                        foreach (var v in player.GetStatistics().Video)
                            maxTier = Math.Max(maxTier, v.GovernorTier);
                    }
                });

                Volatile.Write(ref playing, true);
                await H.PlayToEnd(player, 20000);
                Volatile.Write(ref playing, false);
                stop.Cancel();
                await poll;
            }

            // the first half second is the pipeline starting, not the decoder falling behind
            return (lags.Skip(lags.Count / 8).ToList(), packets.ToList(), maxTier);
        }

        private static double P95Of(List<double> values)
        {
            var sorted = values.OrderBy(x => x).ToArray();
            return sorted.Length == 0 ? 0 : sorted[(int)(sorted.Length * 0.95)];
        }

        [Fact]
        public async Task A_decoder_short_of_realtime_cuts_gop_tails_and_stays_close_to_the_playhead()
        {
            RequireFFmpeg();

            // nothing thinning it, the decoder falls almost half a second further behind every
            // second of playback; the cut drops the tail of each GOP it could not have shown on
            // time instead, and resumes at each keyframe close to the playhead. A cut comes when
            // the next keyframe is due, by which time a decoder at a fraction c of realtime is
            // GOP x (1 - c) behind — about 225 ms here — so the lag stays under a GOP for good
            // where the ungoverned one grows with the clip
            var ungoverned = await PlaySlowDecoder(cut: false);
            var governed = await PlaySlowDecoder(cut: true);

            Assert.Equal(0, ungoverned.MaxTier);
            Assert.True(P95Of(ungoverned.LagMs) > 400,
                $"the ungoverned decoder lagged only {P95Of(ungoverned.LagMs):F0} ms (p95): the stall no longer models a slow decoder");

            Assert.Equal((int)DecodeTier.KeyframesOnly, governed.MaxTier);
            double gopMs = Gop * 1000.0 / Fps;
            Assert.True(P95Of(governed.LagMs) < Math.Min(gopMs, P95Of(ungoverned.LagMs) / 2),
                $"lag p95 {P95Of(governed.LagMs):F0} ms with the cut, {P95Of(ungoverned.LagMs):F0} ms without");

            // what it dropped were GOP tails: every run of dropped packets ends at the keyframe it
            // cut to, which went in — a cut resumes at the very next keyframe, it never skims on
            var p = governed.Packets;
            Assert.Contains(p, x => !x.Sent);
            for (int i = 0; i + 1 < p.Count; i++)
            {
                if (!p[i].Sent && p[i + 1].Sent)
                    Assert.True(p[i + 1].Key, $"a cut ended at the non-key packet {p[i + 1].Pts}, not at a keyframe");
                if (!p[i].Sent && !p[i + 1].Sent)
                    Assert.False(p[i + 1].Key, $"the keyframe {p[i + 1].Pts} was dropped: the cut skimmed on past it");
            }

            int dropped = p.Count(x => !x.Sent);
            Assert.True(dropped < p.Count / 2, $"{dropped} of {p.Count} packets dropped: more than GOP tails");
        }

        [Fact]
        public unsafe void The_key_interval_is_read_from_the_container_index()
        {
            RequireFFmpeg();

            // keyed every half second: the index's sync samples say so before a packet is read
            long Interval(string path)
            {
                var demuxer = new Demuxer();
                try
                {
                    var info = demuxer.Open(path);
                    var st = demuxer.GetStream(info.VideoStreams[0].StreamIndex);
                    return VideoDecodeWorker.IndexKeyIntervalTicks(st, st->time_base);
                }
                finally
                {
                    demuxer.Dispose();
                }
            }

            long gop = Gop * Second / Fps;
            Assert.InRange(Interval(_clips.ShortGopClip(Fps, Seconds, Gop, smooth: true)), gop - Ms, gop + Ms);

            // one keyframe: no interval (nothing could end a skim or a cut)
            Assert.Equal(long.MinValue, Interval(_clips.ShortGopClip(Fps, 6, 600, smooth: true)));
        }

        // ------------------------------------------------------------------------- the key latch

        [Fact]
        public void A_suspended_skim_sends_nothing_but_a_keyframe_until_one_arrives()
        {
            RequireFFmpeg();

            // A skim drops non-key packets while the decoder keeps its old references; a pause (or
            // the playhead entering a gap) suspends the governor mid-skim. The packets after that
            // point went straight into the decoder — P/B frames decoded against references that
            // were never decoded, garbage FFmpeg reports no error for, shown on resume. Here the
            // decode thread "pauses" itself synchronously at the skim's first drop, so the packets
            // that follow are exactly the suspended ones.
            string path = _clips.ShortGopClip(Fps, Seconds, Gop);
            var demuxer = new Demuxer();
            var queue = new PacketQueue(32);
            var landed = new BlockingCollection<long>();
            var log = new ConcurrentQueue<(long Pts, bool Key, bool Sent)>();
            bool playing = false;
            var clock = new PlaybackClock();
            VideoDecodeWorker worker = null;
            try
            {
                var info = demuxer.Open(path);
                int streamIndex = info.VideoStreams[0].StreamIndex;
                demuxer.AttachQueue(streamIndex, queue);
                worker = new VideoDecodeWorker(
                    demuxer, streamIndex, queue,
                    new VideoOpenOptions { EnableHardwareDecode = false, MaxPresentFps = 60 },
                    clock, () => null, () => Volatile.Read(ref playing),
                    (w, pts) => landed.Add(pts.Ticks),
                    governor: new DecodeGovernorSettings { ForcedTier = DecodeTier.KeyframesOnly });
                worker.PacketProbe = (pts, key, sent) =>
                {
                    log.Enqueue((pts, key, sent));
                    if (!sent && !key)
                        Volatile.Write(ref playing, false);
                };

                worker.PrepareSeek(TimeSpan.Zero, SeekMode.Fast);
                worker.OnSeeked(0);
                demuxer.Start();
                worker.Start();
                Assert.True(landed.TryTake(out _, 10000), "the opening frame never presented");

                Volatile.Write(ref playing, true);
                clock.Start();
                worker.WakePresent();

                // until a packet is sent after the first drop: the next keyframe, or (the bug) the
                // non-key packet right after the drop — whose frames then fill the paused queue
                // and park the decode thread short of any keyframe
                bool SentAfterDrop()
                {
                    var l = log.ToArray();
                    int drop = Array.FindIndex(l, x => !x.Sent && !x.Key);
                    return drop >= 0 && l.Skip(drop).Any(x => x.Sent);
                }

                Assert.True(H.WaitUntil(SentAfterDrop, 10000), "the skim never dropped a packet, or nothing was sent after it");
                var after = log.ToArray().SkipWhile(x => x.Sent || x.Key).TakeWhile(x => !x.Key).ToArray();
                Assert.True(after.Length > 1, "no packets between the drop and the next keyframe");
                Assert.True(after.All(x => !x.Sent),
                    $"non-key packets sent to a decoder with no references: {string.Join(",", after.Where(x => x.Sent).Select(x => x.Pts))}");
            }
            finally
            {
                demuxer.Stop();
                queue.Stop();
                worker?.Dispose();
                queue.Dispose();
                demuxer.Dispose();
                landed.Dispose();
            }
        }
    }
}
