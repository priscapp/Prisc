namespace Prisc.VideoSDK.Playback
{
    /// <summary>
    /// Decides which packets an exact seek's pre-roll may decode cheaply. An exact seek starts at
    /// the keyframe before the target and decodes forward, keeping only the <b>floor</b> frame —
    /// the newest one with <c>pts &lt;= target</c> — so every other frame it decodes before the
    /// target is thrown away. A GOP of 2 s at 180 fps is up to 360 frames decoded for one picture,
    /// and recorder output is about two thirds non-reference B-frames (GitHub #187): frames no
    /// other frame predicts from, which the decoder can skip outright
    /// (<c>skip_frame = AVDISCARD_NONREF</c>) without disturbing anything after them.
    ///
    /// A packet is <b>dominated</b> when a packet already sent in this seek has a pts greater than
    /// its own and still at or before the target. A dominated frame can never be the floor: the
    /// dominating packet's frame lies strictly between it and the target. Skipping it is then
    /// safe whatever it is — the decoder honours <c>AVDISCARD_NONREF</c> only for a frame nothing
    /// references, and decodes a dominated reference frame as usual, because later frames need it.
    /// The packet that holds the largest pts at or before the target so far is never dominated
    /// (nothing sent before it beats it), so it is always decoded, and the frame that ends up as
    /// the floor is always one of those — the rule is exact, under variable frame rate too, since
    /// it only compares timestamps, never frame counts or durations.
    ///
    /// It needs nothing but decode-order pts, which is why it lives apart from the worker: no
    /// FFmpeg, no threads. The decode thread owns one instance; packets without a pts are never
    /// dominated (their place in presentation order is unknown) and never dominate.
    /// </summary>
    internal sealed class ExactSeekPreroll
    {
        private const long None = long.MinValue;

        private long _targetTicks = None;
        private long _maxSentAtOrBeforeTarget = None;

        /// <summary>Whether an exact seek's discard phase is running.</summary>
        public bool Active => _targetTicks != None;

        /// <summary>The newest pts sent so far that is at or before the target (MinValue when
        /// none) — diagnostic.</summary>
        public long MaxSentAtOrBeforeTarget => _maxSentAtOrBeforeTarget;

        /// <summary>Starts an exact seek's discard phase towards <paramref name="targetTicks"/>,
        /// or ends any running one when it is <see cref="long.MinValue"/> (a fast seek, or none).
        /// Nothing sent before this call counts: a new seek decodes from a fresh decoder.</summary>
        public void Begin(long targetTicks)
        {
            _targetTicks = targetTicks;
            _maxSentAtOrBeforeTarget = None;
        }

        /// <summary>Ends the discard phase (the floor frame was committed): nothing is dominated
        /// any more.</summary>
        public void End()
        {
            _targetTicks = None;
            _maxSentAtOrBeforeTarget = None;
        }

        /// <summary>
        /// Whether the packet about to be sent is dominated — whether the decoder may skip it if
        /// it is a non-reference frame. Always false outside a discard phase and for a packet
        /// with no pts (<paramref name="ptsTicks"/> = MinValue).
        /// </summary>
        public bool IsDominated(long ptsTicks)
            => Active && ptsTicks != None && _maxSentAtOrBeforeTarget != None && ptsTicks < _maxSentAtOrBeforeTarget;

        /// <summary>
        /// Records a packet the decoder accepted. Only accepted packets count: one the decoder
        /// refused never produces its frame, so it must not make a packet before it skippable.
        /// No-op outside a discard phase and for a packet with no pts.
        /// </summary>
        public void RecordSent(long ptsTicks)
        {
            if (Active && ptsTicks != None && ptsTicks <= _targetTicks && ptsTicks > _maxSentAtOrBeforeTarget)
                _maxSentAtOrBeforeTarget = ptsTicks;
        }
    }
}
