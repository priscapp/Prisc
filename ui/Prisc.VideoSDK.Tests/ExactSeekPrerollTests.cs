using System;
using System.Collections.Generic;
using System.Linq;
using Prisc.VideoSDK.Playback;
using Xunit;

namespace Prisc.VideoSDK.Tests
{
    // The exact-seek pre-roll's dominated-packet rule (GitHub #187) in isolation: which packets
    // of a decode-forward-from-keyframe the decoder may skip if they are non-reference frames,
    // without ever changing the floor frame (the newest pts at or before the target) the seek
    // lands on. Pure: no FFmpeg, no threads.
    public class ExactSeekPrerollTests
    {
        private const long None = long.MinValue;

        private readonly record struct Packet(long Pts, bool IsReference);

        /// <summary>Plays a decode-order packet run through the rule the way the decode thread
        /// does (ask, then record what was accepted) and returns the pts the decoder would put
        /// out: a dominated non-reference packet is skipped, anything else decoded.</summary>
        private static List<long> Decoded(ExactSeekPreroll rule, IEnumerable<Packet> decodeOrder, List<long> dominated = null)
        {
            var output = new List<long>();
            foreach (var p in decodeOrder)
            {
                bool d = rule.IsDominated(p.Pts);
                if (d)
                    dominated?.Add(p.Pts);
                rule.RecordSent(p.Pts);
                if (!(d && !p.IsReference) && p.Pts != None)
                    output.Add(p.Pts);
            }

            return output;
        }

        private static long Floor(IEnumerable<long> pts, long target)
            => pts.Where(p => p <= target).DefaultIfEmpty(None).Max();

        [Fact]
        public void B_frames_before_a_reference_frame_at_or_before_the_target_are_dominated()
        {
            // display I0 B1 B2 P3 B4 B5 P6, decode order I0 P3 B1 B2 P6 B4 B5; target 5
            var rule = new ExactSeekPreroll();
            rule.Begin(5);
            var dominated = new List<long>();
            var order = new[] { new Packet(0, true), new Packet(3, true), new Packet(1, false), new Packet(2, false),
                                new Packet(6, true), new Packet(4, false), new Packet(5, false) };

            var decoded = Decoded(rule, order, dominated);

            Assert.Equal(new long[] { 1, 2 }, dominated);          // P3 ≤ 5 beats them
            Assert.Equal(new long[] { 0, 3, 6, 4, 5 }, decoded);   // P6 > target dominates nothing
            Assert.Equal(5, Floor(decoded, 5));
        }

        [Fact]
        public void A_non_reference_b_frame_that_is_the_floor_is_decoded_under_variable_frame_rate()
        {
            // irregular spacing (a VFR recording): display I0 B40 B70 P100 B180 B230 P250,
            // decode order I0 P100 B40 B70 P250 B180 B230; target 200 — its floor is B180, a
            // non-reference frame, and only frame order (never a frame count) may decide that
            var rule = new ExactSeekPreroll();
            rule.Begin(200);
            var dominated = new List<long>();
            var order = new[] { new Packet(0, true), new Packet(100, true), new Packet(40, false), new Packet(70, false),
                                new Packet(250, true), new Packet(180, false), new Packet(230, false) };

            var decoded = Decoded(rule, order, dominated);

            Assert.Equal(new long[] { 40, 70 }, dominated);
            Assert.Contains(180L, decoded);
            Assert.Equal(180, Floor(decoded, 200));
            Assert.Equal(180, rule.MaxSentAtOrBeforeTarget);
        }

        [Fact]
        public void Packets_without_a_pts_are_never_dominated_and_never_dominate()
        {
            var rule = new ExactSeekPreroll();
            rule.Begin(1000);

            rule.RecordSent(None);
            Assert.Equal(None, rule.MaxSentAtOrBeforeTarget);

            rule.RecordSent(500);
            Assert.False(rule.IsDominated(None));
            Assert.True(rule.IsDominated(400));
            Assert.False(rule.IsDominated(500)); // a repeat of the dominating instant is not beaten by it
        }

        [Fact]
        public void Only_packets_at_or_before_the_target_dominate()
        {
            var rule = new ExactSeekPreroll();
            rule.Begin(100);

            rule.RecordSent(150); // past the target: its frame ends the seek, it can't be the floor
            Assert.False(rule.IsDominated(90));

            rule.RecordSent(100); // exactly on the target counts
            Assert.True(rule.IsDominated(90));
            Assert.False(rule.IsDominated(120)); // a frame past the target is never skipped
        }

        [Fact]
        public void Nothing_is_dominated_outside_a_discard_phase()
        {
            var rule = new ExactSeekPreroll();
            rule.RecordSent(50);
            Assert.False(rule.Active);
            Assert.False(rule.IsDominated(10));

            rule.Begin(100);
            rule.RecordSent(50);
            Assert.True(rule.IsDominated(10));

            rule.End();
            Assert.False(rule.IsDominated(10));

            // a fresh seek starts with nothing sent: the previous seek's packets beat nothing
            rule.Begin(100);
            Assert.False(rule.IsDominated(10));

            rule.Begin(None); // a fast seek
            Assert.False(rule.Active);
        }

        /// <summary>
        /// Random GOPs in decode order — variable frame spacing, runs of up to three B-frames,
        /// some B-frames referenced (b-pyramid) — against random targets: whatever the rule
        /// skips, the floor of what is decoded is the floor of the whole stream.
        /// </summary>
        [Fact]
        public void The_floor_frame_survives_every_random_variable_frame_rate_gop()
        {
            var rng = new Random(187);
            int skipped = 0;
            for (int trial = 0; trial < 2000; trial++)
            {
                // display order: I, then (B* P) groups with irregular spacing
                var display = new List<(long Pts, char Type, bool Ref)>();
                long t = rng.Next(0, 1000);
                display.Add((t, 'I', true));
                int frames = rng.Next(2, 60);
                while (display.Count < frames)
                {
                    int bs = rng.Next(0, 4);
                    for (int b = 0; b < bs; b++)
                    {
                        t += rng.Next(1, 5000);
                        display.Add((t, 'B', bs == 3 && b == 1)); // the middle of three: a pyramid reference
                    }

                    t += rng.Next(1, 5000);
                    display.Add((t, 'P', true));
                }

                // decode order: each anchor (I/P) before the B-frames displayed ahead of it,
                // the pyramid reference first among those
                var decode = new List<Packet>();
                var pendingB = new List<(long Pts, char Type, bool Ref)>();
                foreach (var f in display)
                {
                    if (f.Type == 'B')
                    {
                        pendingB.Add(f);
                        continue;
                    }

                    decode.Add(new Packet(f.Pts, true));
                    decode.AddRange(pendingB.Where(b => b.Ref).Select(b => new Packet(b.Pts, true)));
                    decode.AddRange(pendingB.Where(b => !b.Ref).Select(b => new Packet(b.Pts, false)));
                    pendingB.Clear();
                }

                var all = decode.Select(p => p.Pts).ToList();
                long target = all.Min() + (long)(rng.NextDouble() * (all.Max() - all.Min() + 2000));

                var rule = new ExactSeekPreroll();
                rule.Begin(target);
                var decoded = Decoded(rule, decode);
                skipped += all.Count - decoded.Count;

                Assert.Equal(Floor(all, target), Floor(decoded, target));
            }

            Assert.True(skipped > 1000, $"the rule skipped only {skipped} frames in all"); // not vacuous
        }
    }
}
