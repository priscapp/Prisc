using System;

namespace Prisc.VideoSDK.Playback
{
    /// <summary>Where a queued frame stands against the playback clock.</summary>
    internal enum PresentTiming
    {
        /// <summary>Not due yet: the present thread sleeps (see the out sleep).</summary>
        Early,

        /// <summary>Due, or late by less than the lateness threshold: present it.</summary>
        Due,

        /// <summary>Later than the threshold: present it unless a newer frame has superseded it
        /// (<see cref="PresentPacing.IsSuperseded"/>).</summary>
        Late,
    }

    /// <summary>
    /// The present thread's pacing arithmetic (GitHub #187), FFmpeg-free so it can be tested
    /// against a simulated clock.
    ///
    /// The playback clock runs <see cref="PlaybackClock.Rate"/> times faster than the wall (the
    /// user's playback speed; a speed item bends the clock's domain, not its rate). A frame due
    /// 40 ms of clock time from now is therefore due in 40/Rate ms of <b>wall</b> time, and that
    /// is how long the present thread may sleep: sleeping clock milliseconds as wall milliseconds
    /// overslept every frame by the rate at 8x. The lateness threshold lives in wall time for the
    /// same reason — a fixed number of clock ticks shrinks to nothing at high rates (one frame of
    /// a 60 fps clip is 2 ms of wall time at 8x), which made every frame "late".
    ///
    /// Lateness alone never drops a frame. A late frame is dropped only when the frame queued
    /// behind it is ready and itself already due — then showing the late one would only delay the
    /// frame that should be on screen now. With nothing newer to show, the late frame is the best
    /// picture there is and is presented: the preview may get choppy when decoding cannot keep
    /// up, but it never freezes while the playhead runs on (the old rule dropped every late frame
    /// unconditionally, and a decoder permanently behind the clock then presented nothing at all).
    /// </summary>
    internal static class PresentPacing
    {
        /// <summary>Floor of the lateness threshold, wall time: below this a frame counts as on
        /// time whatever the presentation rate (scheduler jitter alone is a few ms).</summary>
        public const long MinLateWallTicks = 10 * TimeSpan.TicksPerMillisecond;

        /// <summary>A frame due within this much wall time is presented now rather than slept
        /// for (the sleep's own granularity is about this).</summary>
        public const long EarlyWallTicks = 2 * TimeSpan.TicksPerMillisecond;

        /// <summary>Longest single sleep, so a seek, pause or rate change is noticed promptly even
        /// when the next frame is far off.</summary>
        public const int MaxSleepMs = 50;

        /// <summary>The lateness threshold in wall ticks: one presentation interval of
        /// <paramref name="maxPresentFps"/> (a frame less than a display refresh late is still the
        /// right picture), never under <see cref="MinLateWallTicks"/>. Non-positive fps (no
        /// presentation cap) leaves the floor.</summary>
        public static long LateThresholdWallTicks(double maxPresentFps)
        {
            long interval = maxPresentFps > 0 && double.IsFinite(maxPresentFps)
                ? (long)(TimeSpan.TicksPerSecond / maxPresentFps)
                : 0;
            return Math.Max(interval, MinLateWallTicks);
        }

        /// <summary>
        /// Classifies a frame due at <paramref name="frameClockTicks"/> against the clock reading
        /// <paramref name="nowClockTicks"/> at <paramref name="rate"/>. For
        /// <see cref="PresentTiming.Early"/>, <paramref name="sleepMs"/> is the wall time to sleep
        /// before re-evaluating (capped at <see cref="MaxSleepMs"/>); otherwise 0.
        /// </summary>
        public static PresentTiming Classify(long frameClockTicks, long nowClockTicks, double rate,
            long lateThresholdWallTicks, out int sleepMs)
        {
            double r = rate > 0 ? rate : 1.0;
            double untilDueWall = (frameClockTicks - nowClockTicks) / r;
            if (untilDueWall > EarlyWallTicks)
            {
                sleepMs = (int)Math.Min(untilDueWall / TimeSpan.TicksPerMillisecond, MaxSleepMs);
                return PresentTiming.Early;
            }

            sleepMs = 0;
            return -untilDueWall > lateThresholdWallTicks ? PresentTiming.Late : PresentTiming.Due;
        }

        /// <summary>Whether the late frame is superseded by the next queued frame of the same
        /// serial, due at <paramref name="nextFrameClockTicks"/>: true once that frame is due
        /// itself. The caller only asks when such a frame exists — without one, a late frame is
        /// always presented.</summary>
        public static bool IsSuperseded(long nextFrameClockTicks, long nowClockTicks)
            => nextFrameClockTicks <= nowClockTicks;
    }
}
