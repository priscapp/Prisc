using FFmpeg.AutoGen.Abstractions;
using Prisc.VideoSDK.Playback;
using Xunit;

namespace Prisc.VideoSDK.Tests
{
    // FrameQueue's slot bookkeeping in isolation (its slots own AVFrames, so the natives are
    // needed even though no frame data ever moves).
    public unsafe class FrameQueueTests
    {
        private static void RequireFFmpeg() =>
            Assert.SkipUnless(TestFFmpeg.Available, TestFFmpeg.SkipReason);

        private static void Commit(FrameQueue q, int serial, long pts, bool eof = false)
        {
            int slot = q.Reserve();
            Assert.True(slot >= 0);
            q.Commit(slot, serial, pts, eof);
        }

        [Fact]
        public void HasNewerReady_names_the_next_committed_frame_of_the_same_serial()
        {
            RequireFFmpeg();
            using var q = new FrameQueue(4);
            Commit(q, serial: 1, pts: 100);
            Commit(q, serial: 1, pts: 200);
            Commit(q, serial: 1, pts: 300);

            int held = q.PeekWait(0, out _, out long heldPts, out _);
            Assert.Equal(100, heldPts);
            Assert.True(q.HasNewerReady(held, out long next));
            Assert.Equal(200, next); // the oldest newer one: what would present next

            q.Release(held);
            held = q.PeekWait(0, out _, out _, out _);
            Assert.True(q.HasNewerReady(held, out next));
            Assert.Equal(300, next);

            q.Release(held);
            held = q.PeekWait(0, out _, out _, out _);
            Assert.False(q.HasNewerReady(held, out _)); // the newest frame is never superseded
        }

        [Fact]
        public void HasNewerReady_ignores_the_eof_marker_other_serials_and_unfinished_writes()
        {
            RequireFFmpeg();
            using var q = new FrameQueue(4);
            Commit(q, serial: 1, pts: 100);
            Commit(q, serial: 1, pts: long.MaxValue, eof: true); // not a picture
            Commit(q, serial: 2, pts: 50);                       // a seek's frame, not newer content
            int writing = q.Reserve();                            // decode thread mid-download
            Assert.True(writing >= 0);

            int held = q.PeekWait(0, out _, out _, out _);
            Assert.False(q.HasNewerReady(held, out _));

            q.CancelReserve(writing);
        }

        /// <summary>A slot's hardware-download buffer is allocated once and reused across
        /// releases (GitHub #187: a fresh multi-megabyte buffer per frame cost a third of the
        /// download), and allocated again only when the picture's size or format changes, or
        /// when something still holds the old one.</summary>
        [Fact]
        public void A_slots_download_buffer_survives_release_and_reallocates_on_size_or_format_change()
        {
            RequireFFmpeg();
            using var q = new FrameQueue(1);
            const AVPixelFormat nv12 = AVPixelFormat.AV_PIX_FMT_NV12;

            AVFrame* Download(int w, int h, AVPixelFormat format, byte fill)
            {
                int slot = q.Reserve();
                AVFrame* pool = q.PooledDownloadTarget(slot, w, h, format);
                Assert.True(pool != null);
                Assert.Equal((w, h, (int)format), (pool->width, pool->height, pool->format));
                pool->data[0][0] = fill; // what a download writes
                Assert.Equal(0, ffmpeg.av_frame_ref(q.GetFrame(slot), pool));
                q.Commit(slot, serial: 1, ptsTicks: fill, eof: false);

                int peeked = q.PeekWait(0, out _, out _, out _);
                Assert.Equal(fill, q.GetFrame(peeked)->data[0][0]); // the presenter reads the picture
                q.Release(peeked);
                return pool;
            }

            Download(64, 32, nv12, 1);
            Assert.Equal(1, q.PoolAllocations);

            // the same picture shape again: the very same buffer, never a new allocation
            for (byte i = 2; i < 10; i++)
                Download(64, 32, nv12, i);
            Assert.Equal(1, q.PoolAllocations);

            Download(128, 32, nv12, 10); // the stream changed size
            Assert.Equal(2, q.PoolAllocations);
            Download(128, 64, nv12, 11);
            Assert.Equal(3, q.PoolAllocations);
            Download(128, 64, AVPixelFormat.AV_PIX_FMT_P010LE, 12); // a 10-bit stream
            Assert.Equal(4, q.PoolAllocations);
            Download(128, 64, AVPixelFormat.AV_PIX_FMT_P010LE, 13);
            Assert.Equal(4, q.PoolAllocations);

            // a reference held past release (nothing does this today) makes the buffer not
            // writable: the next download must not write over a picture someone still reads
            int s = q.Reserve();
            AVFrame* held = ffmpeg.av_frame_alloc();
            try
            {
                Assert.Equal(0, ffmpeg.av_frame_ref(held, q.PooledDownloadTarget(s, 128, 64, AVPixelFormat.AV_PIX_FMT_P010LE)));
                q.CancelReserve(s);
                Download(128, 64, AVPixelFormat.AV_PIX_FMT_P010LE, 14);
                Assert.Equal(5, q.PoolAllocations);
                Assert.Equal(13, held->data[0][0]); // untouched by the new download
            }
            finally
            {
                ffmpeg.av_frame_free(&held);
            }
        }
    }
}
