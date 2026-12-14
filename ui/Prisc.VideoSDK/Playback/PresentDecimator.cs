using System;

namespace Prisc.VideoSDK.Playback
{
    /// <summary>
    /// Thins a decoded video stream to at most one frame per presentation slot <b>before</b>
    /// anything expensive happens to the frame (GitHub #187). A 180 fps recording under a 2x speed
    /// item asks for 360 source frames per wall second, and every one of them used to be
    /// downloaded from the GPU and queued before the present thread found it late and dropped it:
    /// the download alone (3-5 ms a frame) put the decoder permanently behind the clock, so every
    /// frame arrived late and nothing was ever shown. The display can only show
    /// <see cref="VideoOpenOptions.MaxPresentFps"/> frames a second anyway; the rest are dropped
    /// here at the cost of a few arithmetic operations.
    ///
    /// The slot is a fixed grid in <b>wall</b> time: <c>clockPts / Rate</c> is when the frame is
    /// due on the wall clock (the playback clock runs <see cref="PlaybackClock.Rate"/> times
    /// faster than the wall), and the grid has one slot per presentation interval. The first
    /// frame that lands in a slot is kept and every later one in the same slot is discarded.
    /// That makes the decision a pure function of the frame's pts and the previous frame's, so two
    /// pipelines fed the same timestamps (a stream and its person matte, see
    /// <c>CompositionPlayer.BuildMattePipe</c>) keep exactly the same frames.
    ///
    /// The grid is centred on its slot instants (round to nearest, not floor): pts are truncated
    /// to whole ticks on the way in, so a 60 fps source on a 60 Hz grid puts every frame a hair
    /// before its slot boundary, and a floor would fold consecutive frames into one slot and drop
    /// half of them. Rounding gives every frame half a slot of tolerance either way.
    ///
    /// No FFmpeg and no threads here: the decode thread owns one instance and calls it per frame.
    /// </summary>
    internal sealed class PresentDecimator
    {
        private const long NoSlot = long.MinValue;

        private readonly double _maxPresentFps;
        private long _lastSlot = NoSlot;
        private long _prevClockTicks = long.MinValue; // the previous frame seen, kept or not

        /// <param name="maxPresentFps">Presentation slots per wall second; 0 (or anything not a
        /// positive finite number) disables decimation — every frame is kept.</param>
        public PresentDecimator(double maxPresentFps)
        {
            _maxPresentFps = maxPresentFps > 0 && double.IsFinite(maxPresentFps) ? maxPresentFps : 0;
        }

        /// <summary>Whether this decimator ever discards anything.</summary>
        public bool Enabled => _maxPresentFps > 0;

        /// <summary>The slot rate in use (0 when disabled).</summary>
        public double MaxPresentFps => _maxPresentFps;

        /// <summary>Refresh rates panels and modes are sold at; see <see cref="GridFps"/>.</summary>
        private static readonly int[] StandardRates =
            { 24, 25, 30, 48, 50, 60, 72, 75, 90, 100, 120, 144, 165, 170, 180, 200, 240, 280, 300, 360, 480, 500, 540 };

        /// <summary>
        /// The grid rate a reported refresh rate stands for. Windows reports a mode's rate as the
        /// integer <c>dmDisplayFrequency</c>, truncated: 59 for 59.94 Hz, 119 for 119.88, 143 for
        /// 143.98, 164 for 164.9, 239 for 239.76 — common on laptop panels, TVs and monitors alike.
        /// Taken as it is, a 59-slot grid folds two frames of a 60 fps recording into one slot
        /// every second and drops one: a visible hitch a second at 1x on a machine nowhere near
        /// busy, where the real display drops a frame every 16 s. So a fractional rate rounds up
        /// (59.94 → 60), and an integer one step under a standard rate that is not itself standard
        /// is read as that rate (59 → 60, 143 → 144). Anything else — 0 or less, not finite — is
        /// returned as is (no cap).
        /// </summary>
        public static double GridFps(double reportedHz)
        {
            if (!(reportedHz > 0) || !double.IsFinite(reportedHz))
                return reportedHz;

            double hz = Math.Ceiling(reportedHz - 1e-3);
            if (Array.IndexOf(StandardRates, (int)hz) < 0 && Array.IndexOf(StandardRates, (int)hz + 1) >= 0)
                hz += 1;
            return hz;
        }

        /// <summary>
        /// The wall-time grid slot of a frame due at <paramref name="clockTicks"/> on a clock
        /// running at <paramref name="rate"/> (media time per wall time). A non-positive rate reads
        /// as 1 — the clock rejects one anyway, so this only guards a torn read.
        /// </summary>
        public static long SlotOf(long clockTicks, double rate, double maxPresentFps)
        {
            double r = rate > 0 ? rate : 1.0;
            double wallSeconds = clockTicks / (double)TimeSpan.TicksPerSecond / r;
            return (long)Math.Floor(wallSeconds * maxPresentFps + 0.5);
        }

        /// <summary>
        /// Whether decimation applies to a frame decoded now: only while its presentation is pure
        /// pacing. Not while paused (a frame step walks the queue frame by frame), not in an exact
        /// seek's discard phase (its floor frame is picked from every decoded frame), and not
        /// while a seek's immediate frame or a frame step is owed — both present the next queued
        /// frame whatever the clock says, so it must be the true next one.
        /// </summary>
        public static bool IsActive(bool playing, bool exactSeekDiscarding, bool immediateOwed, bool stepOwed)
            => playing && !exactSeekDiscarding && !immediateOwed && !stepOwed;

        /// <summary>
        /// Decides one decoded frame: true keeps it, false discards it. <paramref name="active"/>
        /// is false whenever every frame matters (see <see cref="IsActive"/>), and an inactive
        /// frame is always kept.
        /// Every kept frame becomes the slot's owner, active or not, so the first playing frame in
        /// a slot a paused frame already filled is discarded as a duplicate.
        ///
        /// Only a frame in the very slot of the last kept one is discarded, never one in an
        /// earlier slot: the clock domain can step backwards (a repeated span maps to the copy
        /// nearest the playhead, a warp edit re-anchors the clock), and such a frame is new
        /// content, not a duplicate.
        ///
        /// A frame whose clock instant repeats the previous frame's exactly is not a finer
        /// sample of the slot: it is source the timeline mapping cannot place, every frame of
        /// which is pinned to one seam instant (past a clip's out-point, inside a gap, before the
        /// first clip — see <c>ProjectTimelineMap.StreamMap.SourceToTimeline</c>). While that
        /// instant is still ahead of the playhead (<paramref name="nowClockTicks"/>) such a frame
        /// is kept: it takes a queue slot like any frame, and the full queue is what stops the
        /// decoder reading on through the rest of the file before the playhead even gets there —
        /// discarding them freed the decoder to run to the end of the file from the last moments
        /// of a clip. Once the instant is due they are discarded, so the decoder skims through
        /// unplaceable source as fast as it decodes, with no download and no present.
        /// </summary>
        public bool Admit(long clockTicks, long nowClockTicks, double rate, bool active)
        {
            if (!Enabled)
                return true;

            bool repeat = clockTicks == _prevClockTicks;
            _prevClockTicks = clockTicks;

            long slot = SlotOf(clockTicks, rate, _maxPresentFps);
            if (active && slot == _lastSlot && !(repeat && clockTicks > nowClockTicks))
                return false;

            _lastSlot = slot;
            return true;
        }

        /// <summary>Forgets the slot owner (a new seek serial: nothing kept before it is on
        /// screen any more, so the first frame after it must never be read as a duplicate).</summary>
        public void Reset()
        {
            _lastSlot = NoSlot;
            _prevClockTicks = long.MinValue;
        }
    }
}
