using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Prisc.VideoSDK.Media;
using Prisc.VideoSDK.Model;
using Prisc.VideoSDK.Playback;
using Xunit;

namespace Prisc.VideoSDK.Tests
{
    /// <summary>These tests take every thread-pool thread in the process, so they run on their own
    /// after everything that runs in parallel.</summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class StarvedThreadPoolCollection
    {
        public const string Name = "StarvedThreadPool";
    }

    /// <summary>
    /// The player's seek loop against a thread pool with nothing to give: a seam hop is due while
    /// the playhead is inside a clip, and a loop that waits for a pool thread starts after the clip
    /// is over, where the hop finds nothing crossed and the lane never lands. Skips when the FFmpeg
    /// natives are absent.
    /// </summary>
    [Collection(StarvedThreadPoolCollection.Name)]
    public class SeekLoopStarvationTests : IDisposable
    {
        private const int W = 64, H = 64, Fps = 30;
        private const long Second = TimeSpan.TicksPerSecond;

        private string _fixture;

        public void Dispose()
        {
            try { if (_fixture != null) File.Delete(_fixture); }
            catch { /* best effort */ }
        }

        [Fact]
        public async Task A_seam_hop_does_not_wait_for_a_thread_pool_thread()
        {
            Assert.SkipUnless(TestFFmpeg.Available, TestFFmpeg.SkipReason);

            // a second row of the same source, entering its clip half a second in: that entry is a
            // seam hop, and it has the clip's one second to land in
            var project = new Project
            {
                Output = new OutputSettings { WidthPx = W, HeightPx = H, FpsNum = Fps, FpsDen = 1, SampleRate = 48000 },
            };
            var sourceId = Guid.NewGuid();
            project.Sources.Add(new Source
            {
                Id = sourceId,
                Path = EncodeFixture(6),
                Streams = { new SourceStream { Index = 0, Kind = StreamKind.Video, Width = W, Height = H, AvgFrameRateNum = Fps, AvgFrameRateDen = 1 } },
            });
            AddClip(project, sourceId, start: 0, length: 3, sourceIn: 0);
            AddClip(project, sourceId, start: 0.5, length: 1, sourceIn: 4.5);
            (Guid, int, int) lane1 = (sourceId, 0, 1);

            using var player = new CompositionPlayer();
            await player.OpenAsync(project, new VideoOpenOptions { EnableHardwareDecode = false });

            // every seek the open asked for has landed once this one has
            await player.SeekAsync(TimeSpan.Zero, SeekMode.Exact);
            int seeks = player.VideoSeekCount(lane1);

            using var starved = StarvedPool.Take();
            player.Play();

            var sw = Stopwatch.StartNew();
            while (player.VideoSeekCount(lane1) == seeks && player.Position.Ticks < 14 * Second / 10 && sw.ElapsedMilliseconds < 10000)
                Thread.Sleep(10);

            Assert.True(player.VideoSeekCount(lane1) > seeks,
                $"the hop into the clip did not run while the pool was starved\n{player.DescribeTransport()}");
        }

        private void AddClip(Project project, Guid sourceId, double start, double length, double sourceIn)
        {
            var track = new Track { Id = Guid.NewGuid(), Kind = TrackKind.Video, Order = project.Tracks.Count };
            project.Tracks.Add(track);
            project.Items.Add(new Item
            {
                Id = Guid.NewGuid(),
                TrackId = track.Id,
                TimelineStartTicks = (long)(start * Second),
                DurationTicks = (long)(length * Second),
                Content = new MediaContent { SourceId = sourceId, StreamIndex = 0, SourceInTicks = (long)(sourceIn * Second) },
            });
        }

        private string EncodeFixture(int seconds)
        {
            _fixture = Path.Combine(Path.GetTempPath(), $"prisc-seek-starvation-test-{Guid.NewGuid():N}.mp4");

            using var writer = new Mp4Writer(_fixture, new Mp4WriterOptions { Width = W, Height = H, FpsNum = Fps, FpsDen = 1 });
            var bgra = new byte[W * H * 4];
            var pin = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            try
            {
                for (int n = 0; n < seconds * Fps; n++)
                {
                    Array.Fill(bgra, (byte)(10 + 20 * (n / Fps)));
                    writer.SubmitVideoFrame(pin.AddrOfPinnedObject(), W * 4, W, H, n);
                }
            }
            finally
            {
                pin.Free();
            }

            writer.Finish();
            return _fixture;
        }

        /// <summary>Holds every thread-pool worker until disposed: the pool is capped at its
        /// minimum, so it cannot grow its way out, and blocking work is queued until a probe item
        /// queued behind it no longer runs.</summary>
        private sealed class StarvedPool : IDisposable
        {
            private readonly ManualResetEventSlim _release = new ManualResetEventSlim();
            private readonly int _maxWorkers, _maxIo;

            private StarvedPool(int maxWorkers, int maxIo)
            {
                _maxWorkers = maxWorkers;
                _maxIo = maxIo;
            }

            public static StarvedPool Take()
            {
                ThreadPool.GetMinThreads(out int minWorkers, out _);
                ThreadPool.GetMaxThreads(out int maxWorkers, out int maxIo);
                var pool = new StarvedPool(maxWorkers, maxIo);
                try
                {
                    Assert.True(ThreadPool.SetMaxThreads(minWorkers, maxIo), "could not cap the thread pool");
                    for (int i = 0; i < minWorkers * 4 + 64; i++)
                    {
                        ThreadPool.QueueUserWorkItem(_ => pool._release.Wait());
                        var probe = new ManualResetEventSlim();
                        ThreadPool.QueueUserWorkItem(_ => probe.Set());
                        if (!probe.Wait(250))
                            return pool;
                    }

                    Assert.Fail("the thread pool kept running work: it could not be starved");
                    return null;
                }
                catch
                {
                    pool.Dispose();
                    throw;
                }
            }

            public void Dispose()
            {
                _release.Set();
                ThreadPool.SetMaxThreads(_maxWorkers, _maxIo);
            }
        }
    }
}
