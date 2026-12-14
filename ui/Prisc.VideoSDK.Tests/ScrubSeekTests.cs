using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Prisc.VideoSDK.Playback;
using Xunit;
using H = Prisc.VideoSDK.Tests.HighFrameRatePlaybackTests;

namespace Prisc.VideoSDK.Tests
{
    // Scrubbing on a machine whose keyframe decode is slower than the drag's seek cadence (GitHub
    // #187 follow-up: two cores on a 3440x1440 recording put a keyframe out in 40-80 ms against the
    // timeline's 40 ms drag). Headless; the slow keyframe is a stall injected before each key
    // packet goes into the decoder, so the result does not depend on the machine.
    public class ScrubSeekTests : IClassFixture<HighFrameRateClips>
    {
        private const long Second = TimeSpan.TicksPerSecond;
        private const long Ms = TimeSpan.TicksPerMillisecond;
        private const int Fps = 60, Seconds = 4, Gop = 30;
        private const int DragSeeks = 20, DragIntervalMs = 40, KeyStallMs = 100;

        private readonly HighFrameRateClips _clips;

        public ScrubSeekTests(HighFrameRateClips clips) => _clips = clips;

        [Fact]
        public async Task A_drag_keeps_showing_keyframes_when_each_takes_longer_than_the_drag_cadence()
        {
            Assert.SkipUnless(TestFFmpeg.Available, TestFFmpeg.SkipReason);

            // Every Fast seek flushes the decoder and starts over at a keyframe. Run back to back,
            // each threw the one before it away before its keyframe was out, and the picture stood
            // still for the whole drag — 300-700 ms behind the pointer until the release. Held
            // until the previous seek's frame is up, the drag coalesces to its newest position and
            // the picture follows it a keyframe decode behind.
            var (project, _, _) = H.ClipProject(_clips.ShortGopClip(Fps, Seconds, Gop, smooth: true), Fps, Seconds);
            var events = new ConcurrentQueue<CompositionPlayer.PipeFrameEvent>();
            int slow = 0;
            var player = new CompositionPlayer { FrameProbe = events.Enqueue };
            player.PacketProbe = (pts, key, sent) =>
            {
                if (sent && key && Volatile.Read(ref slow) == 1)
                    Thread.Sleep(KeyStallMs);
            };

            using (player)
            {
                await player.OpenAsync(project, new VideoOpenOptions { EnableHardwareDecode = false, MaxPresentFps = 60 });
                Assert.True(H.WaitUntil(() => events.Any(e => e.Presented), 10000), "no first frame after open");
                Thread.Sleep(200);
                Volatile.Write(ref slow, 1);

                // the timeline's drag: fire-and-forget Fast seeks on a fixed cadence, sweeping the
                // clip so consecutive seeks mostly want different keyframes
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < DragSeeks; i++)
                {
                    long due = start + i * DragIntervalMs * Stopwatch.Frequency / 1000;
                    while (Stopwatch.GetTimestamp() < due)
                        Thread.Sleep(1);
                    long target = (long)(Second / 10 + (Seconds - 0.3) * Second * i / (DragSeeks - 1));
                    _ = player.SeekAsync(TimeSpan.FromTicks(target), SeekMode.Fast);
                }

                long dragEnd = Stopwatch.GetTimestamp();
                var shown = events.Where(e => e.Presented && !e.Mask && e.Stamp > start && e.Stamp <= dragEnd)
                    .Select(e => e.PtsTicks).ToArray();
                Assert.True(shown.Length >= 3,
                    $"only {shown.Length} frames shown during a {DragSeeks * DragIntervalMs} ms drag whose keyframes take {KeyStallMs} ms each: " +
                    $"[{string.Join(",", shown.Select(p => p / Ms))}] ms; events since the drag started: " +
                    string.Join(",", events.Where(e => e.Stamp > start).Select(e => $"{(e.Presented ? "P" : "c")}{e.PtsTicks / Ms}@{H.WallMs(e.Stamp - start):F0}")) +
                    "\n" + player.DescribeTransport());

                // each a Fast seek's answer: a keyframe (the fixture keys every half second exactly)
                long gop = Gop * Second / Fps;
                Assert.All(shown, p => Assert.True(Math.Abs(p - (p + gop / 2) / gop * gop) <= Ms,
                    $"{p / Ms} ms is not a keyframe"));

                // the release's Exact seek never waits behind a Fast one
                long releaseTarget = 3 * Second + Second / 3;
                await player.SeekAsync(TimeSpan.FromTicks(releaseTarget), SeekMode.Exact).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(H.WaitUntil(() => events.Any(e => e.Presented && !e.Mask && Math.Abs(e.PtsTicks - releaseTarget) <= Second / Fps), 5000),
                    "the release's exact frame never showed");
            }
        }
    }
}
