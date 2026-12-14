using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using Prisc.VideoSDK.Media;
using Prisc.VideoSDK.Playback;
using Xunit;

namespace Prisc.VideoSDK.Tests
{
    // The demuxer resumes reading when a consumer drains its queue to the low-water mark (GitHub
    // #187: a keyframe skim empties a stocked queue at once, and waiting for the reader's next
    // poll throttled it). The callback fires once per drain past the mark, not once per packet.
    // Demuxer.AttachQueue arms it on every queue, audio included (FFmpegVideoPlayer attaches its
    // audio stream's queue to the same demuxer as its video), so the audio paths are covered too:
    // an audio consumer that drains in bursts beside a video one still gets every packet of the
    // file in order, and a consumer still draining after its demuxer is gone wakes nothing.
    public unsafe class PacketQueueLowWaterTests : IDisposable
    {
        private readonly List<string> _files = new List<string>();

        public void Dispose()
        {
            foreach (var f in _files)
            {
                try { File.Delete(f); }
                catch { /* best effort */ }
            }
        }

        /// <summary>A small video + AAC stereo clip, as a recording with a microphone is.</summary>
        private string AvClip(int seconds)
        {
            const int w = 160, h = 90, fps = 30, rate = 48000;
            string path = Path.Combine(Path.GetTempPath(), $"prisc-lowwater-{Guid.NewGuid():N}.mp4");
            _files.Add(path);
            using var writer = new Mp4Writer(path, new Mp4WriterOptions
            {
                Width = w, Height = h, FpsNum = fps, FpsDen = 1,
                Audio = new Mp4AudioOptions { SampleRate = rate, Channels = 2 },
            });
            var bgra = new byte[w * h * 4];
            var pin = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            try
            {
                for (int n = 0; n < fps * seconds; n++)
                {
                    Array.Fill(bgra, (byte)(n * 7 % 256));
                    writer.SubmitVideoFrame(pin.AddrOfPinnedObject(), w * 4, w, h, n);
                }
            }
            finally
            {
                pin.Free();
            }

            var samples = new float[rate * seconds * 2];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = (float)Math.Sin(i * 0.01) * 0.2f;
            writer.SubmitAudioSamples(samples, rate * seconds);
            writer.Finish();
            return path;
        }

        /// <summary>Every packet's dts per stream in file order, read straight off the container.</summary>
        private static Dictionary<int, List<long>> ReferencePackets(string path)
        {
            var result = new Dictionary<int, List<long>>();
            AVFormatContext* fmt = null;
            Assert.True(ffmpeg.avformat_open_input(&fmt, path, null, null) >= 0);
            var pkt = ffmpeg.av_packet_alloc();
            try
            {
                Assert.True(ffmpeg.avformat_find_stream_info(fmt, null) >= 0);
                while (ffmpeg.av_read_frame(fmt, pkt) >= 0)
                {
                    if (!result.TryGetValue(pkt->stream_index, out var list))
                        result[pkt->stream_index] = list = new List<long>();
                    list.Add(pkt->dts);
                    ffmpeg.av_packet_unref(pkt);
                }
            }
            finally
            {
                ffmpeg.av_packet_free(&pkt);
                ffmpeg.avformat_close_input(&fmt);
            }

            return result;
        }
        private static void RequireFFmpeg() =>
            Assert.SkipUnless(TestFFmpeg.Available, TestFFmpeg.SkipReason);

        private static void Fill(PacketQueue queue, int count)
        {
            var pkt = ffmpeg.av_packet_alloc();
            try
            {
                for (int i = 0; i < count; i++)
                {
                    Assert.Equal(0, ffmpeg.av_new_packet(pkt, 16));
                    Assert.True(queue.Put(pkt, eof: false));
                }
            }
            finally
            {
                ffmpeg.av_packet_free(&pkt);
            }
        }

        private static void Drain(PacketQueue queue, int count)
        {
            var pkt = ffmpeg.av_packet_alloc();
            try
            {
                for (int i = 0; i < count; i++)
                {
                    Assert.True(queue.Get(pkt, out _, out _));
                    ffmpeg.av_packet_unref(pkt);
                }
            }
            finally
            {
                ffmpeg.av_packet_free(&pkt);
            }
        }

        [Fact]
        public void Draining_to_the_mark_calls_back_once_per_crossing()
        {
            RequireFFmpeg();

            using var queue = new PacketQueue(8);
            int calls = 0, countAtCall = -1;
            queue.SetLowWater(4, () =>
            {
                calls++;
                countAtCall = queue.Count; // outside the queue's lock: reading it must not deadlock
            });

            Fill(queue, 10);
            Drain(queue, 5); // 10 -> 5: above the mark
            Assert.Equal(0, calls);

            Drain(queue, 1); // 5 -> 4: the crossing
            Assert.Equal(1, calls);
            Assert.Equal(4, countAtCall);

            Drain(queue, 4); // on down to empty: no more calls
            Assert.Equal(1, calls);

            // refilled past the mark and drained again: one more
            Fill(queue, 6);
            Drain(queue, 2);
            Assert.Equal(2, calls);
        }

        [Fact]
        public void A_demuxer_feeds_an_audio_queue_drained_in_bursts_every_packet_in_order()
        {
            RequireFFmpeg();

            string path = AvClip(6);
            var reference = ReferencePackets(path);
            Assert.Equal(2, reference.Count);

            using var demuxer = new Demuxer();
            demuxer.Open(path);
            int videoIndex = ffmpeg.av_find_best_stream(demuxer.FormatContext, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
            int audioIndex = ffmpeg.av_find_best_stream(demuxer.FormatContext, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
            Assert.True(videoIndex >= 0 && audioIndex >= 0);

            // the queue sizes FFmpegVideoPlayer uses
            using var videoQueue = new PacketQueue(32);
            using var audioQueue = new PacketQueue(64);
            demuxer.AttachQueue(videoIndex, videoQueue);
            demuxer.AttachQueue(audioIndex, audioQueue);
            demuxer.Start();

            // video drains steadily; audio in bursts with pauses between them, as the audio
            // decode worker does when its ring buffer is full and it waits on the output — each
            // burst takes its queue down past the low-water mark and so wakes the reader
            var got = new Dictionary<int, List<long>> { [videoIndex] = new List<long>(), [audioIndex] = new List<long>() };
            Exception failure = null;
            void Consume(PacketQueue queue, int stream, int burst, int pauseMs)
            {
                var pkt = ffmpeg.av_packet_alloc();
                try
                {
                    int n = 0;
                    while (queue.Get(pkt, out _, out bool eof))
                    {
                        if (eof)
                            return;
                        got[stream].Add(pkt->dts);
                        ffmpeg.av_packet_unref(pkt);
                        if (++n % burst == 0)
                            Thread.Sleep(pauseMs);
                    }
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    ffmpeg.av_packet_free(&pkt);
                }
            }

            var video = new Thread(() => Consume(videoQueue, videoIndex, 1, 1)) { IsBackground = true };
            var audio = new Thread(() => Consume(audioQueue, audioIndex, 20, 60)) { IsBackground = true };
            video.Start();
            audio.Start();
            bool videoDone = video.Join(30000);
            bool audioDone = audio.Join(30000);
            string state = demuxer.Describe();
            demuxer.Stop();
            videoQueue.Stop();
            audioQueue.Stop();

            Assert.True(videoDone && audioDone, $"the consumers never reached the end: {state}, " +
                $"video {got[videoIndex].Count}/{reference[videoIndex].Count}, audio {got[audioIndex].Count}/{reference[audioIndex].Count}");
            Assert.Null(failure);
            Assert.Equal(reference[videoIndex], got[videoIndex]);
            Assert.Equal(reference[audioIndex], got[audioIndex]);
        }

        [Fact]
        public void A_consumer_draining_past_the_mark_after_its_demuxer_is_disposed_wakes_nothing()
        {
            RequireFFmpeg();

            // teardown order lets a decode thread drain its queue after the demuxer is gone: the
            // low-water callback then reaches a disposed reader, which must ignore it
            string path = AvClip(1);
            var demuxer = new Demuxer();
            demuxer.Open(path);
            int audioIndex = ffmpeg.av_find_best_stream(demuxer.FormatContext, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
            using var queue = new PacketQueue(64);
            demuxer.AttachQueue(audioIndex, queue);
            Fill(queue, DemuxBudget.MinPacketsPerStream);
            demuxer.Dispose();

            Drain(queue, DemuxBudget.MinPacketsPerStream); // crosses the mark on the way down
            Assert.Equal(0, queue.Count);
        }
    }
}
