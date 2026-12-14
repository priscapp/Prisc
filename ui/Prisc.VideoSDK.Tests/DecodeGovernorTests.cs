using System;
using System.Collections.Generic;
using System.Linq;
using Prisc.VideoSDK.Playback;
using Xunit;

namespace Prisc.VideoSDK.Tests
{
    // The decode governor's decisions (GitHub #187), pure: no FFmpeg, no threads, simulated time.
    public class DecodeGovernorTests
    {
        private const long Second = TimeSpan.TicksPerSecond;
        private const long Ms = TimeSpan.TicksPerMillisecond;
        private const double Grid = 60;

        /// <summary>Feeds <paramref name="count"/> consecutive frames of a <paramref name="fps"/>
        /// stream playing at <paramref name="speed"/> (source ticks per clock tick), starting at
        /// source frame <paramref name="first"/>. Returns the clock instant of the last one.</summary>
        private static long Feed(DecodeGovernor g, int count, double fps, double speed = 1.0, int first = 0)
        {
            long clock = 0;
            for (int k = first; k < first + count; k++)
            {
                long src = (long)(k / fps * Second);
                clock = (long)(src / speed);
                g.OnFrame(src, clock);
            }

            return clock;
        }

        private static DecodeTier Decide(DecodeGovernor g, long wall, long nowClock, double knownSlope = double.NaN,
            bool key = false, long keyClock = long.MinValue, double rate = 1.0)
            => g.Decide(wall, nowClock, rate, knownSlope, key, keyClock);

        /// <summary>Shows the governor two key packets <paramref name="intervalSec"/> of source
        /// apart: the key interval a skim's hold is bounded by. Without one, it never skims.</summary>
        private static DecodeGovernor Keys(DecodeGovernor g, double intervalSec = 0.5)
        {
            g.OnKeyPacket(100 * Second);
            g.OnKeyPacket(100 * Second + (long)(intervalSec * Second));
            return g;
        }

        // ----------------------------------------------------------------------- the rate trigger

        [Fact]
        public void A_source_rate_three_times_the_presentation_rate_skips_non_reference_frames()
        {
            var g = new DecodeGovernor(DecodeGovernorSettings.Default, 180, Grid);
            long clock = Feed(g, 10, 180);
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 0, clock));
            Assert.InRange(g.LastRequiredRate, 179, 181);
        }

        [Theory]
        [InlineData(60, 1.0, 1.0)]  // a 60 fps recording at 1x: R = 60
        [InlineData(120, 1.0, 1.0)] // 120: still under 3 x 60
        [InlineData(60, 2.0, 1.0)]  // a 2x speed item on 60 fps: 120
        public void Moderate_source_rates_decode_in_full(double fps, double speed, double rate)
        {
            var g = new DecodeGovernor(DecodeGovernorSettings.Default, fps, Grid);
            long clock = Feed(g, 10, fps, speed);
            Assert.Equal(DecodeTier.Full, Decide(g, 0, clock, rate: rate));
        }

        [Fact]
        public void The_playback_rate_and_a_speed_item_both_raise_the_required_rate()
        {
            // 60 fps under a 2x item (slope 2) at transport 2x: 240 source frames per wall second
            var g = new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid);
            long clock = Feed(g, 10, 60, speed: 2.0);
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 0, clock, rate: 2.0));
            Assert.InRange(g.LastRequiredRate, 239, 241);
        }

        [Fact]
        public void No_presentation_cap_disables_the_rate_trigger()
        {
            var g = new DecodeGovernor(DecodeGovernorSettings.Default, 240, maxPresentFps: 0);
            long clock = Feed(g, 10, 240, speed: 4.0);
            Assert.Equal(DecodeTier.Full, Decide(g, 0, clock));
        }

        [Fact]
        public void Seam_pinned_and_backward_frames_do_not_move_the_speed_estimate()
        {
            var g = new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid);
            long clock = Feed(g, 8, 60);
            Assert.InRange(g.RequiredRate(1.0, double.NaN), 59, 61);

            // source the map cannot place: every frame pinned to one seam instant. Read as pairs,
            // each is a source step over a zero clock step — an infinite slope, were it counted
            for (int k = 8; k < 40; k++)
                g.OnFrame((long)(k / 60.0 * Second), clock + 5 * Second);
            Assert.InRange(g.RequiredRate(1.0, double.NaN), 59, 61);

            // a repeated span: the clock domain steps back, then plays on at 1x
            g.OnFrame((long)(40 / 60.0 * Second), 0);
            for (int k = 41; k < 45; k++)
                g.OnFrame((long)(k / 60.0 * Second), (long)((k - 40) / 60.0 * Second));
            Assert.InRange(g.RequiredRate(1.0, double.NaN), 59, 61);
        }

        [Fact]
        public void The_known_playing_speed_caps_the_estimate()
        {
            var g = new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid);
            // a slope read across a seam: a source frame for every sixtieth of a frame of clock time
            for (int k = 0; k < 10; k++)
                g.OnFrame((long)(k / 60.0 * Second), (long)(k / 3600.0 * Second));
            Assert.True(g.RequiredRate(1.0, double.NaN) > 1000);

            // the player knows the playhead plays at 1x
            Assert.InRange(g.RequiredRate(1.0, 1.0), 59, 61);
            Assert.Equal(DecodeTier.Full, Decide(g, 0, (long)(9 / 3600.0 * Second), knownSlope: 1.0));

            // a freeze consumes no source: no rate demand at all
            Assert.Equal(0, g.RequiredRate(1.0, 0.0));
        }

        [Fact]
        public void The_estimate_holds_while_skipping_thins_the_decoded_frames()
        {
            // under SkipNonReference only every third frame comes out; slopes are per pair, and the
            // frame rate is read from the spacing only while decoding in full, so R does not read
            // a third as high and drop out of the tier
            var g = new DecodeGovernor(DecodeGovernorSettings.Default, 180, Grid);
            long clock = Feed(g, 20, 180);
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 0, clock));
            for (int k = 30; k < 90; k += 3)
                g.OnFrame((long)(k / 180.0 * Second), (long)(k / 180.0 * Second));
            Assert.InRange(g.RequiredRate(1.0, double.NaN), 179, 181);
        }

        [Fact]
        public void A_discontinuity_keeps_the_speed_but_forgets_the_position()
        {
            var g = new DecodeGovernor(DecodeGovernorSettings.Default, 180, Grid);
            long clock = Feed(g, 10, 180);
            Assert.True(g.LagTicks(clock + Second, 1.0) > 0);

            g.Discontinuity(); // a seek: the next frame pairs with nothing, the position is unknown
            Assert.Equal(0, g.LagTicks(clock + Second, 1.0));
            g.OnFrame(0, 10 * Second); // far away: no slope from the pair
            Assert.InRange(g.RequiredRate(1.0, double.NaN), 179, 181);
        }

        // ------------------------------------------------------------------- hysteresis and dwell

        [Fact]
        public void Skipping_ends_only_when_rate_and_lag_are_low_and_the_dwell_has_passed()
        {
            var g = new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid);
            long clock = Feed(g, 10, 60, speed: 4.0); // R = 240
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 0, clock));

            // the speed item ends: R = 150, between the exit (120) and entry (180) factors — stay
            clock = Feed(g, 10, 60, speed: 2.5, first: 100);
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 5 * Second, clock));

            // R = 60, caught up — but not a second in the tier yet
            clock = Feed(g, 10, 60, first: 200);
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 500 * Ms, clock));

            // R low but the decoder still 50 ms behind the playhead
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 2 * Second, clock + 50 * Ms));

            // all three: back to full
            Assert.Equal(DecodeTier.Full, Decide(g, 2 * Second, clock));
        }

        [Fact]
        public void A_decoder_falling_behind_skips_then_skims_keyframes()
        {
            var g = Keys(new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid));
            long clock = Feed(g, 10, 60);
            Assert.Equal(DecodeTier.Full, Decide(g, 0, clock + 100 * Ms));
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 0, clock + 130 * Ms));
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, 0, clock + 260 * Ms));
            Assert.InRange(g.LastLagTicks, 259 * Ms, 261 * Ms);
        }

        [Fact]
        public void Lag_is_wall_time_at_any_playback_rate()
        {
            // 200 ms of clock behind at 4x is 50 ms of wall time: not behind enough to act on
            var g = new DecodeGovernor(DecodeGovernorSettings.Default, 30, Grid);
            long clock = Feed(g, 10, 30);
            Assert.Equal(DecodeTier.Full, Decide(g, 0, clock + 200 * Ms, rate: 4.0));
            Assert.InRange(g.LastLagTicks, 49 * Ms, 51 * Ms);
        }

        [Fact]
        public void A_keyframe_skim_ends_only_at_a_key_packet_close_to_the_playhead()
        {
            var g = Keys(new DecodeGovernor(DecodeGovernorSettings.Default, 180, Grid));
            long clock = Feed(g, 10, 180);
            long now = clock + 400 * Ms;
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, 0, now));

            // a non-key packet never ends it, nor does a key packet still well behind the playhead
            // (at 2x, 460 ms of clock is 230 ms of wall time), nor one whose instant is unknown
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, 10 * Second, now));
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, 10 * Second, now, key: true, keyClock: now - 230 * Ms));
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, 10 * Second, now, key: true, keyClock: now - 460 * Ms, rate: 2.0));
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, 10 * Second, now, key: true));

            // the first key close enough to catch up from: decoding resumes there, skipping
            // non-reference frames, and that keyframe is the decoder's position — its small lag is
            // far from sending it straight back
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 10 * Second, now, key: true, keyClock: now - 100 * Ms));
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 10 * Second, now + 10 * Ms));
            Assert.InRange(g.LastLagTicks, 109 * Ms, 111 * Ms);

            // a key ahead of the playhead ends a skim too, and the decoder then stands ahead
            var g2 = Keys(new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid));
            clock = Feed(g2, 10, 60);
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g2, 0, clock + 400 * Ms));
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g2, 0, clock + 400 * Ms, key: true, keyClock: clock + Second));
            Assert.True(g2.LagTicks(clock + 400 * Ms, 1.0) < 0);
        }

        [Fact]
        public void After_a_skim_ends_the_lag_gets_a_grace_period_before_another()
        {
            var settings = DecodeGovernorSettings.Default;
            var g = Keys(new DecodeGovernor(settings, 180, Grid));
            long clock = Feed(g, 10, 180);
            long now = clock + 400 * Ms;
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, 0, now));

            // resumes at a key 150 ms behind; the playhead runs on while the decoder's first
            // frames are still in flight — past the entry lag, but inside the grace: tier 1 holds
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 0, now, key: true, keyClock: now - 150 * Ms));
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, settings.KeyOnlyReentryGraceTicks - Ms, now + 150 * Ms));

            // still that far behind once the grace is over: skim again
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, settings.KeyOnlyReentryGraceTicks, now + 150 * Ms));
        }

        [Fact]
        public void A_skim_ends_further_behind_once_the_playhead_has_left_a_fast_item()
        {
            // the decoder has been decoding 10x content (median slope 10) and fell behind
            var settings = DecodeGovernorSettings.Default;
            var g = Keys(new DecodeGovernor(settings, 120, Grid));
            long clock = Feed(g, 10, 120, speed: 10.0);
            long now = clock + 400 * Ms;
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, 0, now, knownSlope: 10.0));

            // still inside the item: a key 300 ms behind is no place to resume
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, 0, now, knownSlope: 10.0, key: true, keyClock: now - 300 * Ms));

            // the playhead has left it (1x): the decoder will race through the item's tail, so the
            // item's last keyframe is a fine place to resume even 300 ms behind — skimming on would
            // hold it for a whole 1x GOP. Not one beyond the wider bound, though
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, 0, now, knownSlope: 1.0, key: true, keyClock: now - 600 * Ms));
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 0, now, knownSlope: 1.0, key: true, keyClock: now - 300 * Ms));

            // the next skim waits for the lag to grow past where decoding resumed, not just past
            // the usual threshold — even after the grace
            long later = settings.KeyOnlyReentryGraceTicks + Ms;
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, later, now + 90 * Ms, knownSlope: 1.0));
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, later, now + 110 * Ms, knownSlope: 1.0));
        }

        [Fact]
        public void A_lag_inside_the_grace_from_full_decoding_still_skips_non_reference_frames()
        {
            var settings = DecodeGovernorSettings.Default;
            var g = Keys(new DecodeGovernor(settings, 60, Grid));
            long clock = Feed(g, 10, 60);
            long now = clock + 400 * Ms;
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, 0, now));
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 0, now, key: true, keyClock: now));
            g.Suspend(); // a seek: back to full
            g.OnFrame(Second, now);
            Assert.Equal(DecodeTier.Full, Decide(g, 50 * Ms, now + 300 * Ms)); // landed 300 ms behind: the floor
            // losing ground from there, inside the grace: tier 1, not a second skim
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 100 * Ms, now + 450 * Ms));
        }

        [Fact]
        public void A_quick_reentry_doubles_the_dwell()
        {
            var settings = new DecodeGovernorSettings();
            var g = new DecodeGovernor(settings, 60, Grid);
            long clock = Feed(g, 10, 60);

            long wall = 0;
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, wall, clock + 130 * Ms));
            wall += settings.SkipMinDwellTicks;
            Assert.Equal(DecodeTier.Full, Decide(g, wall, clock)); // dwell served, caught up

            // back behind half a second later: the next stay must be twice as long
            wall += 500 * Ms;
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, wall, clock + 130 * Ms));
            long entered = wall;
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, entered + 3 * settings.SkipMinDwellTicks / 2, clock));
            Assert.Equal(DecodeTier.Full, Decide(g, entered + 2 * settings.SkipMinDwellTicks, clock));

            // a re-entry long after the last exit starts from the minimum again
            wall = entered + 2 * settings.SkipMinDwellTicks + settings.ReentryWindowTicks + Second;
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, wall, clock + 130 * Ms));
            Assert.Equal(DecodeTier.Full, Decide(g, wall + settings.SkipMinDwellTicks, clock));
        }

        [Fact]
        public void Suspending_returns_to_full_decoding()
        {
            var g = Keys(new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid));
            long clock = Feed(g, 10, 60);
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, 0, clock + Second));
            g.Suspend();
            Assert.Equal(DecodeTier.Full, g.Tier);
            Assert.Equal(DecodeTier.Full, Decide(g, 0, clock + Second)); // position unknown: no lag
        }

        [Fact]
        public void A_forced_tier_overrides_every_threshold()
        {
            var g = new DecodeGovernor(new DecodeGovernorSettings { ForcedTier = DecodeTier.KeyframesOnly }, 30, Grid);
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, 0, 0, key: true, keyClock: Second));
        }

        // ------------------------------------------------------------------------- simulation

        /// <summary>
        /// A decoder model under the governor: an <paramref name="fps"/> source (60 by default)
        /// with a <paramref name="gop"/>-frame GOP (120 by default; 0 = a single keyframe) whose
        /// frames are I/P on every third and non-reference B otherwise, played at
        /// <paramref name="speed"/> (source per clock) under clock rate <paramref name="rate"/>,
        /// decoded at <paramref name="capacityFps"/> decoded frames per wall second. Skipped
        /// frames (non-reference under tier 1, non-key under tier 2) cost nothing; the decoder may
        /// run at most four presentation slots ahead of the playhead (the frame queue). With
        /// <paramref name="mapNextKey"/> each packet also carries the clock instant of the next
        /// keyframe, as the worker maps it, and the governor starts out knowing the key interval,
        /// as the worker seeds it from the container's index: <paramref name="indexed"/>, the next
        /// keyframe is the one the index names — which is what the GOP-tail cut acts on — and
        /// otherwise (a container without an index) only the estimate, the last key packet plus
        /// the key interval. Without <paramref name="mapNextKey"/> the model is the governor as
        /// the older tests pinned it, lag triggers only. <paramref name="gops"/> replaces the
        /// fixed GOP with a repeating pattern of GOP lengths (frames), a stream keyed on scene
        /// cuts. Returns the tier at every packet, the lag
        /// (wall) at every decoded frame, and the wall instant each decoded frame reaches the
        /// screen: when it is due, or at once if it comes out late (the present rule shows a late
        /// frame unless a newer one is due, and this decoder is sequential).
        /// </summary>
        private static (List<(double Wall, DecodeTier Tier)> Tiers, List<double> LagMs, List<double> ShownAt) Simulate(
            double capacityFps, double speed, double seconds, int gop = 120, double fps = 60, double rate = 1.0,
            bool mapNextKey = false, bool indexed = true, int[] gops = null)
        {
            bool IsKeyAt(int k) => gops != null ? IsKey(gops, k) : gop > 0 ? k % gop == 0 : k == 0;

            var g = new DecodeGovernor(DecodeGovernorSettings.Default, fps, Grid);
            if (mapNextKey && gop > 0)
                g.SeedKeyInterval((long)(gop / fps * Second));
            var tiers = new List<(double, DecodeTier)>();
            var lags = new List<double>();
            var shown = new List<double>();
            double t = 0; // wall seconds; the playhead (clock) is t x rate
            for (int k = 0; t < seconds; k++)
            {
                double clk = k / fps / speed;
                long clkTicks = (long)(clk * Second);
                bool key = IsKeyAt(k), reference = k % 3 == 0;
                if (key)
                {
                    long next = long.MinValue;
                    if (mapNextKey && indexed && (gops != null || gop > 0))
                    {
                        int n = k + 1;
                        while (!IsKeyAt(n))
                            n++;
                        next = (long)(n / fps * Second);
                    }

                    g.OnKeyPacket((long)(k / fps * Second), next);
                }

                // as VideoDecodeWorker.GovernPacket: the known keyframe, else the estimate
                long nextKey = long.MinValue;
                bool known = g.NextKeySrcTicks != long.MinValue;
                if (known)
                    nextKey = (long)(g.NextKeySrcTicks / speed);
                else if (mapNextKey && g.KeyIntervalTicks != long.MinValue && g.LastKeySrcTicks != long.MinValue)
                    nextKey = (long)((g.LastKeySrcTicks + g.KeyIntervalTicks) / speed);
                long now = (long)(t * rate * Second);
                var tier = g.Decide((long)(t * Second), now, rate, speed, key, clkTicks, nextKey, known);
                tiers.Add((t, tier));

                bool decoded = tier switch
                {
                    DecodeTier.KeyframesOnly => key,
                    DecodeTier.SkipNonReference => reference,
                    _ => true,
                };
                if (!decoded)
                    continue;

                t += 1 / capacityFps;
                g.OnFrame((long)(k / fps * Second), clkTicks);
                double due = clk / rate; // wall instant the frame is due
                lags.Add((t - due) * 1000);
                shown.Add(Math.Max(t, due));
                double ahead = due - t - 4 / Grid;
                if (ahead > 0)
                    t += ahead; // queue full: blocked until the playhead catches up
            }

            return (tiers, lags, shown);
        }

        /// <summary>Whether frame <paramref name="k"/> starts a GOP of the repeating pattern of GOP
        /// lengths <paramref name="gops"/> (frames).</summary>
        private static bool IsKey(int[] gops, int k)
        {
            k %= gops.Sum();
            foreach (int len in gops)
            {
                if (k == 0)
                    return true;
                if (k < len)
                    return false;
                k -= len;
            }

            return false;
        }

        private static double P95(List<double> values)
        {
            var sorted = values.OrderBy(v => v).ToArray();
            return sorted.Length == 0 ? 0 : sorted[(int)(sorted.Length * 0.95)];
        }

        /// <summary>The longest the picture holds one frame, ms, from <paramref name="from"/>
        /// (wall seconds) to <paramref name="to"/>.</summary>
        private static double MaxHoldMs(List<double> shownAt, double from, double to)
        {
            double prev = from, max = 0;
            foreach (double s in shownAt.Where(s => s >= from && s <= to).OrderBy(s => s))
            {
                max = Math.Max(max, s - prev);
                prev = s;
            }

            return Math.Max(max, to - prev) * 1000;
        }

        private static int Transitions(List<(double Wall, DecodeTier Tier)> tiers, double from)
        {
            int n = 0;
            for (int i = 1; i < tiers.Count; i++)
            {
                if (tiers[i].Wall >= from && tiers[i].Tier != tiers[i - 1].Tier)
                    n++;
            }

            return n;
        }

        [Fact]
        public void A_decoder_just_short_of_realtime_settles_into_skipping()
        {
            // 55 decodes a second against 60 needed: full decoding falls behind a little, skipping
            // non-reference frames keeps up easily. The dwell backoff must settle it into skipping
            // instead of flapping in and out every few seconds.
            var (tiers, lags, _) = Simulate(capacityFps: 55, speed: 1.0, seconds: 40);
            Assert.DoesNotContain(tiers, x => x.Tier == DecodeTier.KeyframesOnly);
            // backed off to the longest dwell: at most one exit and one re-entry per stay
            Assert.InRange(Transitions(tiers, from: 20), 0, 4);
            Assert.True(tiers.Where(x => x.Wall >= 20).Count(x => x.Tier == DecodeTier.SkipNonReference)
                        > tiers.Count(x => x.Wall >= 20) / 2, "mostly skipping once settled");
            Assert.True(lags.Max() < 200, $"lag peaked at {lags.Max():F0} ms");
        }

        [Fact]
        public void A_decoder_far_short_of_the_demand_skims_without_flapping()
        {
            // 4x on a decoder good for 70 frames a second: I/P only (80/s) are too many, so it
            // skims keyframes to catch up, resumes at a keyframe ahead, and repeats. The decoder's
            // lag stays bounded (sampled at decoded frames: this bounds how far behind the decoder
            // runs, not how stale the picture gets between keyframes — see the hold tests below),
            // and tiers change at most a few times per GOP — never per packet.
            var (tiers, lags, _) = Simulate(capacityFps: 70, speed: 4.0, seconds: 30);
            Assert.Contains(tiers, x => x.Tier == DecodeTier.KeyframesOnly);
            double gopWallSec = 2.0 / 4.0;
            Assert.InRange(Transitions(tiers, from: 0), 1, (int)(30 / gopWallSec * 2) + 2);
            Assert.True(lags.Skip(lags.Count / 10).Max() < 600, $"lag peaked at {lags.Max():F0} ms");
        }

        [Fact]
        public void A_decoder_that_keeps_up_never_leaves_full_decoding()
        {
            var (tiers, lags, _) = Simulate(capacityFps: 120, speed: 1.0, seconds: 20);
            Assert.All(tiers, x => Assert.Equal(DecodeTier.Full, x.Tier));
            Assert.True(lags.Max() < 30);
        }

        // ------------------------------------------------------------------- landings and gaps

        /// <summary>A seek while playing (a cut seam's hop, Home/End, a rate change): the clock
        /// runs on while the decoder seeks, so its first frame lands behind by however long that
        /// took. Then the decoder catches up at <paramref name="decodeSpeed"/> times realtime.
        /// Returns the tiers decided every 10 ms over <paramref name="ms"/>.</summary>
        private static List<DecodeTier> AfterLanding(DecodeGovernor g, long landingLagMs, double decodeSpeed, int ms)
        {
            g.Discontinuity();
            var tiers = new List<DecodeTier>();
            int fed = -1;
            for (int i = 0; i * 10 < ms; i++)
            {
                long wall = i * 10 * Ms;
                long now = 50 * Second + landingLagMs * Ms + wall; // the playhead
                // the 60 fps frames decoded so far, the first at the landing instant
                for (int n = (int)(decodeSpeed * wall * 60 / Second); fed < n; )
                {
                    fed++;
                    long frame = 50 * Second + (long)(fed / 60.0 * Second);
                    g.OnFrame(frame, frame);
                }

                tiers.Add(Decide(g, 10 * Second + wall, now, knownSlope: 1.0));
            }

            return tiers;
        }

        [Theory]
        [InlineData(150)] // past the tier-1 lag (120 ms): a second of thinned frames after every cut
        [InlineData(350)] // past the skim lag (250 ms): the picture held until the next keyframe
        [InlineData(1200)]
        public void A_seek_landing_behind_the_playhead_is_not_read_as_overload(long landingLagMs)
        {
            var g = Keys(new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid));
            Feed(g, 10, 60);

            // a decoder twice as fast as realtime works the landing off in full
            Assert.All(AfterLanding(g, landingLagMs, decodeSpeed: 2.0, ms: 2000), t => Assert.Equal(DecodeTier.Full, t));
        }

        [Fact]
        public void A_decoder_losing_ground_after_a_landing_is_still_thinned()
        {
            var settings = DecodeGovernorSettings.Default;
            var g = Keys(new DecodeGovernor(settings, 60, Grid));
            Feed(g, 10, 60);

            // lands 300 ms behind, then decodes at half realtime: the lag grows 5 ms every 10 ms
            var tiers = AfterLanding(g, 300, decodeSpeed: 0.5, ms: 400);
            int skip = tiers.IndexOf(DecodeTier.SkipNonReference), skim = tiers.IndexOf(DecodeTier.KeyframesOnly);
            Assert.True(skip > 0 && skim > skip, $"tiers: {string.Join(",", tiers.Select(t => (int)t))}");

            // tier 1 once the lag is past the floor by the growth margin, the skim past the reentry
            // margin (the lag grows 5 ms a step; whole frames, 17 ms apart, blur it either way)
            Assert.InRange(skip * 5, settings.SkipLagGrowthTicks / Ms - 20, settings.SkipLagGrowthTicks / Ms + 20);
            Assert.InRange(skim * 5, settings.KeyOnlyReentryMarginTicks / Ms - 20, settings.KeyOnlyReentryMarginTicks / Ms + 20);
        }

        [Fact]
        public void The_landing_floor_is_forgotten_once_the_decoder_has_caught_up()
        {
            var g = Keys(new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid));
            Feed(g, 10, 60);
            g.Discontinuity();
            g.OnFrame(Second, Second);
            Assert.Equal(DecodeTier.Full, Decide(g, 0, Second + 300 * Ms)); // the floor
            g.OnFrame(2 * Second, 2 * Second);
            Assert.Equal(DecodeTier.Full, Decide(g, Second, 2 * Second + 20 * Ms)); // caught up
            // from here a lag is the decoder's own again, judged on its level
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, Second, 2 * Second + 130 * Ms));
        }

        [Fact]
        public void Frames_the_map_cannot_place_leave_the_position_unknown()
        {
            // lane 0 crossing a gap: every frame the decoder puts out maps to the seam the gap
            // starts at. That instant falls behind as the playhead plays on through the gap, but
            // the decoder is not behind — it is skimming source nothing shows, as fast as it
            // decodes. Pinned as a position, it read as a lag that grew with wall time and skimmed
            // keyframes past the first frames of the clip after the gap
            var g = Keys(new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid));
            long clock = Feed(g, 60, 60);
            long seam = clock + Second / 60;
            for (int k = 60; k < 200; k++)
                g.OnFrame((long)(k / 60.0 * Second), seam);
            Assert.Equal(0, g.LagTicks(seam + 2 * Second, 1.0));
            Assert.Equal(DecodeTier.Full, Decide(g, 0, seam + 2 * Second));
        }

        // ----------------------------------------------------------------------- skim hold bound

        [Fact]
        public void No_skim_before_a_key_interval_is_known()
        {
            // a stream with one keyframe (or whose second has not come yet): a skim would drop
            // every packet to the end of the clip. Tier 1 keeps the picture moving instead
            var g = new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid);
            long clock = Feed(g, 10, 60);
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 0, clock + Second));
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 0, clock + 10 * Second));
        }

        [Theory]
        [InlineData(1.0, 1600, 1400)] // a 2 s GOP at 1x: a keyframe can be 2 s on
        [InlineData(10.0, 260, 0)]    // at 10x the same GOP is 200 ms of wall time
        public void A_skim_starts_only_when_the_next_keyframe_cannot_hold_the_picture_long(
            double speed, long enterLagMs, long notEnterLagMs)
        {
            var settings = DecodeGovernorSettings.Default;
            var g = Keys(new DecodeGovernor(settings, 60, Grid), intervalSec: 2.0);
            long clock = Feed(g, 10, 60, speed);
            Assert.Equal(2 * Second / speed, g.MaxSkimHoldTicks(1.0, speed), precision: 0);

            // the farthest the next keyframe can be is one interval on from the decoder's
            // position: past the playhead by the interval minus the lag. A skim from a lag
            // smaller than that minus the max hold could hold one picture for longer
            if (notEnterLagMs > settings.KeyOnlyEnterLagTicks / Ms)
                Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 0, clock + notEnterLagMs * Ms, knownSlope: speed));
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, 0, clock + enterLagMs * Ms, knownSlope: speed));
        }

        [Fact]
        public void A_skim_stops_at_a_keyframe_whose_successor_would_land_too_far_ahead()
        {
            // a 2 s GOP at 1x, skimming from 1.6 s behind
            var g = Keys(new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid), intervalSec: 2.0);
            long clock = Feed(g, 10, 60);
            long now = clock + 1600 * Ms;
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, 0, now, knownSlope: 1.0));

            // a key 1.6 s behind: the next one is at most 400 ms past the playhead — skim on to it
            Assert.Equal(DecodeTier.KeyframesOnly, Decide(g, 0, now, knownSlope: 1.0, key: true, keyClock: now - 1600 * Ms));

            // a key 1.4 s behind: the next could be 600 ms past the playhead, a 600 ms hold —
            // resume here, behind but moving, rather than wait for it
            Assert.Equal(DecodeTier.SkipNonReference, Decide(g, 0, now, knownSlope: 1.0, key: true, keyClock: now - 1400 * Ms));
            Assert.InRange(g.LagTicks(now, 1.0), 1399 * Ms, 1401 * Ms);
        }

        [Fact]
        public void The_hold_bound_follows_the_timeline_to_the_next_keyframe()
        {
            // the playhead has left a 10x item (1x now) while the decoder, 400 ms behind, still
            // works through the item's tail. At the playhead's speed a 2 s GOP reads as a 2 s
            // hold, so no skim; but the next keyframe is still inside the item, a fifth of a
            // second of clock on — the mapped instant the worker passes says so, and the skim
            // that clears the tail goes ahead
            var g = Keys(new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid), intervalSec: 2.0);
            long clock = Feed(g, 10, 60, speed: 10.0);
            long now = clock + 400 * Ms;
            Assert.Equal(DecodeTier.SkipNonReference, g.Decide(0, now, 1.0, 1.0, false, long.MinValue));
            Assert.Equal(DecodeTier.KeyframesOnly, g.Decide(0, now, 1.0, 1.0, false, long.MinValue, clock + 200 * Ms));

            // and a skim ends at a key whose successor the timeline puts well past the playhead
            Assert.Equal(DecodeTier.SkipNonReference,
                g.Decide(0, now, 1.0, 1.0, true, now - 600 * Ms, now + 1500 * Ms));
        }

        [Fact]
        public void An_inflated_nominal_rate_gives_way_to_the_observed_one()
        {
            // a container whose only rate is the timebase guess (r_frame_rate 1000) on a 30 fps
            // clip: read as the source rate, R = 1000 would pin non-reference skipping at 1x
            var g = new DecodeGovernor(DecodeGovernorSettings.Default, 1000, Grid);
            long clock = Feed(g, 20, 30);
            Assert.InRange(g.RequiredRate(1.0, 1.0), 29, 31);
            Assert.Equal(DecodeTier.Full, Decide(g, 0, clock, knownSlope: 1.0));
        }

        [Theory]
        [InlineData(120)] // the recorder's 2 s GOP
        [InlineData(600)] // a 10 s GOP (Prisc's own exports, many imported files)
        [InlineData(0)]   // a single keyframe
        public void At_1x_a_decoder_too_slow_even_to_skip_never_holds_a_picture_for_long(int gop)
        {
            // 15 decodes a second against the 20 reference frames tier 1 needs: the decoder falls
            // behind for good. Skimming at its first chance held the picture until the next
            // keyframe — up to a whole GOP, the rest of the clip with one keyframe — the #187
            // freeze at plain 1x. Bounded, the picture keeps moving, behind but never long still
            var (tiers, _, shown) = Simulate(capacityFps: 15, speed: 1.0, seconds: 40, gop: gop);
            double hold = MaxHoldMs(shown, 1, 40);
            Assert.True(hold < 800, $"the picture held one frame for {hold:F0} ms");
            if (gop == 0)
                Assert.DoesNotContain(tiers, x => x.Tier == DecodeTier.KeyframesOnly);
        }

        // ------------------------------------------------------------------------ the GOP-tail cut

        [Fact]
        public void A_keyframe_already_due_cuts_the_rest_of_the_gop()
        {
            // 60 ms behind, and the latest the next keyframe can be is 10 ms behind the playhead:
            // every frame before it would be late, so the rest of the GOP goes, at once — no
            // 250 ms lag first, no hold (the keyframe is due already)
            var g = Keys(new DecodeGovernor(DecodeGovernorSettings.Default, 240, Grid), intervalSec: 2.0);
            long clock = Feed(g, 10, 240, speed: 8.0);
            long now = clock + 60 * Ms * 8;
            Assert.Equal(DecodeTier.SkipNonReference, g.Decide(0, now, 8.0, 1.0, false, long.MinValue, now + Ms, true));
            Assert.Equal(DecodeTier.KeyframesOnly, g.Decide(0, now, 8.0, 1.0, false, long.MinValue, now - 10 * Ms * 8, true));

            // decoding resumes at that keyframe, a little behind the playhead
            Assert.Equal(DecodeTier.SkipNonReference, g.Decide(10 * Ms, now + 10 * Ms * 8, 8.0, 1.0, true, now - 10 * Ms * 8));
        }

        [Fact]
        public void A_decoder_a_moment_behind_keeps_its_gop_tail()
        {
            // a frame or two behind (not past KeyCutMinLagTicks) is nothing to cut for
            var settings = DecodeGovernorSettings.Default;
            var g = Keys(new DecodeGovernor(settings, 60, Grid), intervalSec: 2.0);
            long clock = Feed(g, 10, 60);
            long now = clock + settings.KeyCutMinLagTicks - Ms;
            Assert.Equal(DecodeTier.Full, g.Decide(0, now, 1.0, 1.0, false, long.MinValue, now - Ms, true));
            now = clock + settings.KeyCutMinLagTicks + 5 * Ms;
            Assert.Equal(DecodeTier.KeyframesOnly, g.Decide(0, now, 1.0, 1.0, false, long.MinValue, now - Ms, true));
        }

        [Fact]
        public void The_cut_needs_no_grace_after_a_skim_but_waits_out_a_landing()
        {
            var settings = DecodeGovernorSettings.Default;
            var g = Keys(new DecodeGovernor(settings, 60, Grid), intervalSec: 0.5);
            long clock = Feed(g, 10, 60);

            // a skim resumes at a key 40 ms behind; the next GOP's tail is due 100 ms later, well
            // inside the re-entry grace: the cut goes ahead anyway (it comes once a GOP at most)
            long now = clock + 40 * Ms;
            Assert.Equal(DecodeTier.KeyframesOnly, g.Decide(0, now, 1.0, 1.0, false, long.MinValue, now - Ms, true));
            Assert.Equal(DecodeTier.SkipNonReference, g.Decide(0, now, 1.0, 1.0, true, now - 40 * Ms));
            g.OnFrame(Second, now - 20 * Ms);
            Assert.Equal(DecodeTier.KeyframesOnly,
                g.Decide(100 * Ms, now + 60 * Ms, 1.0, 1.0, false, long.MinValue, now + 50 * Ms, true));

            // a seek landed 300 ms behind with the next key already due: that lag is the landing's,
            // and the decoder is left to work it off in full — until it loses ground past it
            g.Suspend();
            g.Discontinuity();
            g.OnFrame(5 * Second, 5 * Second);
            long landed = 5 * Second + 300 * Ms;
            Assert.Equal(DecodeTier.Full, g.Decide(Second, landed, 1.0, 1.0, false, long.MinValue, landed - 100 * Ms, true));
            Assert.Equal(DecodeTier.Full, g.Decide(Second, landed + 40 * Ms, 1.0, 1.0, false, long.MinValue, landed - 100 * Ms, true));
            Assert.Equal(DecodeTier.KeyframesOnly, g.Decide(Second, landed + 60 * Ms, 1.0, 1.0, false, long.MinValue, landed - 100 * Ms, true));
        }

        [Fact]
        public void The_containers_key_interval_stands_in_until_the_stream_shows_its_own()
        {
            // the index declares 2 s; the first key packet of the run: the interval is known at
            // once, so the first GOP can already be cut
            var g = new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid);
            Assert.Equal(long.MinValue, g.KeyIntervalTicks);
            g.SeedKeyInterval(2 * Second);
            g.OnKeyPacket(0);
            Assert.Equal(2 * Second, g.KeyIntervalTicks);
            Assert.Equal(0, g.LastKeySrcTicks);

            // two key packets show the stream's own interval, which replaces the container's
            g.OnKeyPacket(Second);
            Assert.Equal(Second, g.KeyIntervalTicks);

            // nothing usable is no hint
            var g2 = new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid);
            g2.SeedKeyInterval(0);
            g2.SeedKeyInterval(long.MinValue);
            Assert.Equal(long.MinValue, g2.KeyIntervalTicks);
        }

        [Theory]
        // h1440_240fps at 8x on the hardware decoder: 640 reference frames a second needed, 560
        // decoded — 12% short of what non-reference skipping needs
        [InlineData(240, 8.0, 1.0, 560, 80)]
        // h2160_120fps at 8x on the same: 320 needed, 246 decoded (23% short)
        [InlineData(120, 8.0, 1.0, 246, 100)]
        // the bpyramid clip under a 10x item (1800 fps of source) on two cores: a quarter of what
        // tier 1 needs
        [InlineData(180, 1.0, 10.0, 150, 160)]
        public void A_decoder_short_of_what_skipping_needs_keeps_its_lag_low_by_cutting_gop_tails(
            double fps, double rate, double speed, double capacity, double maxP95Ms)
        {
            int gop = (int)(2 * fps);
            var (tiers, lags, shown) = Simulate(capacity, speed, seconds: 8, gop: gop, fps: fps, rate: rate, mapNextKey: true);
            // from the start: the container's key interval lets even the first GOP be cut
            double gopWallMs = 2000 / (speed * rate);
            Assert.True(P95(lags) < maxP95Ms, $"lag p95 {P95(lags):F0} ms (GOP {gopWallMs:F0} ms of wall time)");
            Assert.Contains(tiers, x => x.Tier == DecodeTier.KeyframesOnly);

            // a cut never holds the picture: the keyframe it skips to is due already
            double hold = MaxHoldMs(shown, 1, 8);
            Assert.True(hold < Math.Max(maxP95Ms, 1000 / Grid * 2), $"the picture held one frame for {hold:F0} ms");

            // the lag triggers alone, as before: the decoder lets the lag climb to the skim's
            // 250 ms first (and the cell judged by it failed)
            var (_, oldLags, _) = Simulate(capacity, speed, seconds: 8, gop: gop, fps: fps, rate: rate, mapNextKey: false);
            Assert.True(P95(oldLags) > P95(lags),
                "the cut made no difference: the scenario no longer models the problem");
        }

        [Fact]
        public void A_decoder_that_keeps_up_is_never_cut()
        {
            var (tiers, _, _) = Simulate(capacityFps: 120, speed: 1.0, seconds: 20, mapNextKey: true);
            Assert.All(tiers, x => Assert.Equal(DecodeTier.Full, x.Tier));
        }

        [Theory]
        [InlineData(new[] { 90, 150, 60, 240, 600 })]  // x264 with scene cuts: anything up to its keyint
        [InlineData(new[] { 120, 120, 120, 120, 600 })] // regular for as long as the governor remembers, then not
        [InlineData(new[] { 60, 600 })]
        public void A_gop_longer_than_the_recent_ones_is_never_cut_short_of_its_keyframe(int[] gops)
        {
            // A stream keyed on scene cuts at 1x, on decoders from half of realtime to just short
            // of it. The key interval the governor knows is the longest of the last few; cutting
            // on that estimate, a decoder 30 ms behind one interval into a longer GOP dropped the
            // rest of it — the keyframe "already due" was up to nine seconds further on, and the
            // picture stood still until the playhead got there. The cut goes only by a keyframe
            // the index names: where it does, every cut still lands on a keyframe that is due
            // (no hold); where there is no index, there is no cut, and the picture keeps moving
            // as it did on the lag triggers alone
            foreach (double capacity in new[] { 30.0, 45.0, 55.0, 58.0 })
            {
                var (_, _, plain) = Simulate(capacity, 1.0, seconds: 60, gops: gops);
                var (_, _, indexedShown) = Simulate(capacity, 1.0, seconds: 60, mapNextKey: true, gops: gops);
                var (unindexedTiers, _, unindexedShown) = Simulate(capacity, 1.0, seconds: 60, mapNextKey: true, indexed: false, gops: gops);

                double bound = MaxHoldMs(plain, 1, 60) + 150;
                Assert.True(MaxHoldMs(indexedShown, 1, 60) < bound,
                    $"{capacity} fps, indexed: the picture held one frame for {MaxHoldMs(indexedShown, 1, 60):F0} ms");
                Assert.True(MaxHoldMs(unindexedShown, 1, 60) < bound,
                    $"{capacity} fps, no index: the picture held one frame for {MaxHoldMs(unindexedShown, 1, 60):F0} ms");
                Assert.DoesNotContain(unindexedTiers, x => x.Tier == DecodeTier.KeyframesOnly);
            }
        }

        [Fact]
        public void A_keyframe_the_map_pins_behind_the_decoder_is_not_due()
        {
            // the next keyframe lies past the clip's out-point, and the timeline map pins what it
            // cannot place to a seam — here one the playhead passed two seconds ago (an earlier
            // clip of the same source). Read as due, the rest of this clip was dropped for a
            // keyframe the clip never reaches
            var g = Keys(new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid), intervalSec: 2.0);
            long clock = Feed(g, 10, 60);
            long now = clock + 60 * Ms;
            Assert.Equal(DecodeTier.Full, g.Decide(0, now, 1.0, 1.0, false, long.MinValue, clock - 2 * Second, true));
            Assert.Equal(DecodeTier.KeyframesOnly, g.Decide(0, now, 1.0, 1.0, false, long.MinValue, clock + 10 * Ms, true));
        }

        [Fact]
        public void An_estimated_keyframe_is_never_cut_to()
        {
            // due by the key interval's estimate only: no cut, however far behind (the lag
            // triggers still thin as before)
            var g = Keys(new DecodeGovernor(DecodeGovernorSettings.Default, 60, Grid), intervalSec: 2.0);
            long clock = Feed(g, 10, 60);
            long now = clock + 60 * Ms;
            Assert.Equal(DecodeTier.Full, g.Decide(0, now, 1.0, 1.0, false, long.MinValue, now - Ms));
            Assert.Equal(DecodeTier.KeyframesOnly, g.Decide(0, now, 1.0, 1.0, false, long.MinValue, now - Ms, true));

            // a key packet says what follows it only when the caller knew; a discontinuity forgets
            g.OnKeyPacket(200 * Second, 203 * Second);
            Assert.Equal(203 * Second, g.NextKeySrcTicks);
            g.OnKeyPacket(203 * Second);
            Assert.Equal(long.MinValue, g.NextKeySrcTicks);
            g.OnKeyPacket(205 * Second, 207 * Second);
            g.Discontinuity();
            Assert.Equal(long.MinValue, g.NextKeySrcTicks);
        }
    }
}
