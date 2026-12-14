using System;
using System.Collections.Generic;
using Prisc.VideoSDK.Playback;
using Xunit;

namespace Prisc.VideoSDK.Tests
{
    // The pure halves of the #187 preview fix: presentation-slot decimation (decode thread) and
    // wall-time pacing (present thread). No FFmpeg, no threads — CI runs every one of these.
    public class PresentPacingTests
    {
        private const long Second = TimeSpan.TicksPerSecond;
        private const long Ms = TimeSpan.TicksPerMillisecond;

        /// <summary>Frame <paramref name="k"/> of a <paramref name="fps"/> stream, truncated to
        /// whole ticks the way the worker stamps pts.</summary>
        private static long FramePts(long k, double fps) => (long)(k / fps * Second);

        /// <summary>The frames <paramref name="d"/> keeps, the playhead at
        /// <paramref name="now"/> (by default far past them all: every frame already due).</summary>
        private static List<long> Kept(PresentDecimator d, IEnumerable<long> clockTicks, double rate, bool active = true,
            long now = long.MaxValue)
        {
            var kept = new List<long>();
            foreach (long t in clockTicks)
            {
                if (d.Admit(t, now, rate, active))
                    kept.Add(t);
            }

            return kept;
        }

        private static IEnumerable<long> Frames(int count, double fps, double speed = 1.0)
        {
            // a speed item maps source pts into output time divided by its factor
            for (int k = 0; k < count; k++)
                yield return (long)(FramePts(k, fps) / speed);
        }

        // ------------------------------------------------------------------------- decimator

        /// <summary>The kept frames are one per slot: as many as the slots the input spans (the
        /// grid is centred on its instants, so the first and last slots are half-filled), spaced
        /// <paramref name="stride"/> input frames apart on average after the first. A frame whose
        /// pts lands exactly on a slot edge may fall either side of it, so a single spacing can
        /// be one off — never more.</summary>
        private static void AssertStride(List<long> kept, List<long> input, int stride)
        {
            int n = input.Count;
            Assert.InRange(kept.Count, n / stride, n / stride + 1);
            for (int i = 2; i < kept.Count; i++)
                Assert.InRange(input.IndexOf(kept[i]) - input.IndexOf(kept[i - 1]), stride - 1, stride + 1);
            double mean = (input.IndexOf(kept[^1]) - input.IndexOf(kept[1])) / (double)(kept.Count - 2);
            Assert.InRange(mean, stride - 0.1, stride + 0.1);
        }

        [Theory]
        [InlineData(59.0, 60.0)]    // Windows' dmDisplayFrequency for 59.94 Hz
        [InlineData(59.94, 60.0)]
        [InlineData(119.0, 120.0)]
        [InlineData(143.0, 144.0)]
        [InlineData(164.0, 165.0)]
        [InlineData(239.0, 240.0)]
        [InlineData(60.0, 60.0)]
        [InlineData(24.0, 24.0)]    // standard itself: never bumped to 25
        [InlineData(144.0, 144.0)]
        [InlineData(75.0, 75.0)]
        [InlineData(0.0, 0.0)]      // no cap stays no cap
        public void A_reported_refresh_rate_is_read_as_the_standard_rate_it_stands_for(double reported, double grid)
            => Assert.Equal(grid, PresentDecimator.GridFps(reported));

        [Theory]
        [InlineData(59.0)]
        [InlineData(59.94)]
        public void A_60fps_stream_on_a_display_reported_just_under_60hz_loses_nothing(double reported)
        {
            // taken as it is, a 59-slot grid folds two frames into one slot every second: a hitch a
            // second at 1x on the most common recording format, on an idle machine
            var d = new PresentDecimator(PresentDecimator.GridFps(reported));
            Assert.Equal(240, Kept(d, Frames(240, 60), rate: 1.0).Count);
        }

        [Fact]
        public void A_240fps_stream_on_a_60hz_grid_keeps_every_fourth_frame()
        {
            var d = new PresentDecimator(60);
            var input = new List<long>(Frames(240, 240));
            AssertStride(Kept(d, input, rate: 1.0), input, 4);
        }

        [Theory]
        [InlineData(60.0, 60.0)]
        [InlineData(30.0, 60.0)]
        [InlineData(59.94, 60.0)]
        [InlineData(60.0, 144.0)]
        public void A_stream_at_or_under_the_grid_rate_loses_nothing(double fps, double grid)
        {
            // truncated pts sit a hair before every slot boundary at equal rates; a floor grid
            // would fold neighbours together and drop half the frames
            var d = new PresentDecimator(grid);
            int n = (int)(fps * 4);
            Assert.Equal(n, Kept(d, Frames(n, fps), rate: 1.0).Count);
        }

        [Theory]
        [InlineData(2.0, 6)]   // 180 fps at 2x = 360 frames per output second → 1 in 6
        [InlineData(4.0, 12)]
        public void A_speed_item_thins_by_the_output_rate(double speed, int stride)
        {
            var d = new PresentDecimator(60);
            var input = new List<long>(Frames(720, 180, speed));
            AssertStride(Kept(d, input, rate: 1.0), input, stride);
        }

        [Theory]
        [InlineData(1.0, 60)]
        [InlineData(4.0, 15)]
        [InlineData(8.0, 8)]
        public void The_grid_is_in_wall_time_so_the_playback_rate_scales_it(double rate, int expected)
        {
            // one second of a 60 fps clip: at 4x it lasts 250 ms of wall time, 15 refreshes
            var d = new PresentDecimator(60);
            var kept = Kept(d, Frames(60, 60), rate);
            Assert.InRange(kept.Count, expected - 1, expected + 1);
        }

        [Fact]
        public void A_seam_constant_run_is_skimmed_once_the_playhead_reaches_it()
        {
            // frames no segment plays all map to the seam's timeline instant: once it is due
            // they are unplaceable source, discarded without download or present
            var d = new PresentDecimator(60);
            long seam = 2 * Second;
            var input = new List<long> { seam - 40 * Ms, seam, seam, seam, seam, seam + 20 * Ms, seam + 40 * Ms };
            var kept = Kept(d, input, rate: 1.0, now: seam);
            Assert.Equal(new List<long> { seam - 40 * Ms, seam, seam + 20 * Ms, seam + 40 * Ms }, kept);
        }

        [Fact]
        public void A_seam_constant_run_ahead_of_the_playhead_is_kept_for_backpressure()
        {
            // still in the future, each pinned frame takes a queue slot like any frame: that is
            // what stops the decoder reading on to the end of the file from a clip's last moments
            var d = new PresentDecimator(60);
            long seam = 2 * Second;
            var input = new List<long> { seam - 40 * Ms, seam, seam, seam, seam };
            Assert.Equal(input, Kept(d, input, rate: 1.0, now: seam - 100 * Ms));
        }

        [Fact]
        public void A_frame_stepping_back_into_an_earlier_slot_is_kept()
        {
            // a repeated span maps to the copy nearest the playhead, and a warp edit re-anchors
            // the clock: going backwards is new content, never a duplicate
            var d = new PresentDecimator(60);
            Assert.True(d.Admit(5 * Second, 0, 1.0, active: true));
            Assert.True(d.Admit(Second, 0, 1.0, active: true));
            Assert.False(d.Admit(Second + Ms, 0, 1.0, active: true));
        }

        [Fact]
        public void Inactive_frames_are_all_kept_and_own_their_slot()
        {
            var d = new PresentDecimator(60);
            Assert.Equal(240, Kept(d, Frames(240, 240), rate: 1.0, active: false).Count);

            // the first playing frame in the slot the last paused frame filled is a duplicate
            long last = FramePts(239, 240);
            Assert.False(d.Admit(last + Ms, 0, 1.0, active: true));
        }

        [Fact]
        public void Reset_forgets_the_slot_owner()
        {
            var d = new PresentDecimator(60);
            Assert.True(d.Admit(Second, 0, 1.0, active: true));
            Assert.False(d.Admit(Second + Ms, 0, 1.0, active: true));
            d.Reset();
            Assert.True(d.Admit(Second + Ms, 0, 1.0, active: true));
        }

        [Theory]
        [InlineData(0.0)]
        [InlineData(-5.0)]
        [InlineData(double.NaN)]
        [InlineData(double.PositiveInfinity)]
        public void A_non_positive_cap_disables_decimation(double fps)
        {
            var d = new PresentDecimator(fps);
            Assert.False(d.Enabled);
            Assert.Equal(240, Kept(d, Frames(240, 240), rate: 1.0).Count);
        }

        [Theory]
        [InlineData(true, false, false, false, true)]
        [InlineData(false, false, false, false, false)] // paused: steps walk frame by frame
        [InlineData(true, true, false, false, false)]   // exact seek picks its floor from every frame
        [InlineData(true, false, true, false, false)]   // a seek's immediate frame is owed
        [InlineData(true, false, false, true, false)]   // a frame step is owed
        public void Decimation_is_active_only_while_purely_pacing(bool playing, bool discarding, bool immediate, bool step, bool expected)
        {
            Assert.Equal(expected, PresentDecimator.IsActive(playing, discarding, immediate, step));
        }

        // ----------------------------------------------------------------------------- pacing

        private sealed class FakeTime : IMonotonicTime
        {
            public TimeSpan Elapsed { get; set; }
        }

        [Theory]
        [InlineData(1.0)]
        [InlineData(4.0)]
        [InlineData(8.0)]
        public void An_early_frame_sleeps_its_wall_time_not_its_clock_time(double rate)
        {
            var time = new FakeTime();
            var clock = new PlaybackClock(time) { Rate = rate };
            clock.Start();
            long threshold = PresentPacing.LateThresholdWallTicks(60);

            // a frame 40 ms of clock time ahead is due in 40/rate ms of wall time
            long frame = clock.Position.Ticks + 40 * Ms;
            var timing = PresentPacing.Classify(frame, clock.Position.Ticks, clock.Rate, threshold, out int sleepMs);
            double wallMs = 40 / rate;
            if (wallMs > 2)
            {
                Assert.Equal(PresentTiming.Early, timing);
                Assert.InRange(sleepMs, (int)wallMs - 1, (int)Math.Ceiling(wallMs));
            }
            else
            {
                Assert.Equal(PresentTiming.Due, timing);
            }

            // after sleeping that long on the wall the frame is due, not late
            time.Elapsed += TimeSpan.FromMilliseconds(wallMs);
            Assert.Equal(PresentTiming.Due,
                PresentPacing.Classify(frame, clock.Position.Ticks, clock.Rate, threshold, out _));
        }

        [Fact]
        public void A_far_off_frame_sleeps_in_bounded_steps()
        {
            var timing = PresentPacing.Classify(10 * Second, 0, 1.0, PresentPacing.LateThresholdWallTicks(60), out int sleepMs);
            Assert.Equal(PresentTiming.Early, timing);
            Assert.Equal(PresentPacing.MaxSleepMs, sleepMs);
        }

        [Theory]
        [InlineData(1.0)]
        [InlineData(4.0)]
        [InlineData(8.0)]
        public void Lateness_is_measured_in_wall_time(double rate)
        {
            var time = new FakeTime();
            var clock = new PlaybackClock(time) { Rate = rate };
            clock.Start();
            long threshold = PresentPacing.LateThresholdWallTicks(60); // 16.7 ms
            long frame = clock.Position.Ticks;

            // 12 ms of wall time late is inside one 60 Hz refresh at any rate — at 8x that is
            // 96 ms of clock time, which the old clock-tick threshold called late
            time.Elapsed += TimeSpan.FromMilliseconds(12);
            Assert.Equal(PresentTiming.Due,
                PresentPacing.Classify(frame, clock.Position.Ticks, clock.Rate, threshold, out _));

            time.Elapsed += TimeSpan.FromMilliseconds(10);
            Assert.Equal(PresentTiming.Late,
                PresentPacing.Classify(frame, clock.Position.Ticks, clock.Rate, threshold, out _));
        }

        [Theory]
        [InlineData(60.0, 166_666)]
        [InlineData(144.0, 100_000)] // 6.9 ms refresh: the 10 ms floor wins
        [InlineData(0.0, 100_000)]
        public void The_lateness_threshold_is_one_refresh_with_a_floor(double fps, long expected)
        {
            Assert.Equal(expected, PresentPacing.LateThresholdWallTicks(fps));
        }

        [Fact]
        public void A_late_frame_is_superseded_only_by_a_due_successor()
        {
            long now = 5 * Second;
            Assert.True(PresentPacing.IsSuperseded(now - Ms, now));
            Assert.True(PresentPacing.IsSuperseded(now, now));
            Assert.False(PresentPacing.IsSuperseded(now + Ms, now));
        }
    }
}
