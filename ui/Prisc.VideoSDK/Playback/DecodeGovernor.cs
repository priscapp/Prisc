using System;

namespace Prisc.VideoSDK.Playback
{
    /// <summary>How much of the coded stream the decoder is asked to decode (see
    /// <see cref="DecodeGovernor"/>).</summary>
    internal enum DecodeTier
    {
        /// <summary>Every packet, every frame.</summary>
        Full = 0,

        /// <summary>Every packet, but the decoder skips frames nothing references
        /// (<c>skip_frame = AVDISCARD_NONREF</c>): the non-reference B-frames, about two thirds of
        /// what the recorder writes (NVENC and x264 with B-frames). Their reference frames still
        /// decode, so the stream stays intact and decoding resumes in full on any packet.</summary>
        SkipNonReference = 1,

        /// <summary>Keyframes only: every non-key packet is dropped before the decoder sees it,
        /// and each key packet is decoded on its own (sent, drained, flushed) so its picture comes
        /// out at once, whatever the decoder's internal pipelining.</summary>
        KeyframesOnly = 2,
    }

    /// <summary>Thresholds for <see cref="DecodeGovernor"/>. <see cref="Default"/> is what
    /// playback runs with; tests inject their own to force a tier.</summary>
    internal sealed class DecodeGovernorSettings
    {
        private const long Ms = TimeSpan.TicksPerMillisecond;

        public static DecodeGovernorSettings Default { get; } = new DecodeGovernorSettings();

        /// <summary>Enter <see cref="DecodeTier.SkipNonReference"/> when the required source rate
        /// reaches this many times <see cref="VideoOpenOptions.MaxPresentFps"/>: at three source
        /// frames per presentation slot, decimation keeps at most one in three anyway, so skipping
        /// the non-reference two thirds costs (nearly) nothing on screen.</summary>
        public double SkipRateFactor { get; init; } = 3.0;

        /// <summary>Leave <see cref="DecodeTier.SkipNonReference"/> only once the required rate is
        /// under this factor (hysteresis against <see cref="SkipRateFactor"/>).</summary>
        public double SkipExitRateFactor { get; init; } = 2.0;

        /// <summary>Enter <see cref="DecodeTier.SkipNonReference"/> when the decoder's newest frame
        /// is this far behind the playhead (wall time), whatever the rate: the decoder cannot keep
        /// up with full decoding on this machine. After a seek lands (see
        /// <see cref="SkipLagGrowthTicks"/>) the lag must also have grown since.</summary>
        public long SkipEnterLagTicks { get; init; } = 120 * Ms;

        /// <summary>Leave <see cref="DecodeTier.SkipNonReference"/> only once the decoder is no
        /// more than this far behind (it has caught up). Also where a lag floor (see
        /// <see cref="SkipLagGrowthTicks"/>) is forgotten: the decoder has caught up with the
        /// playhead, so from here on any lag is its own.</summary>
        public long SkipExitLagTicks { get; init; } = 30 * Ms;

        /// <summary>
        /// A lag the decoder did not cause is not a reason to thin. A seek taken while playing (a
        /// cut seam's hop, a lane entering a clip, Home/End, a rate change, resuming after a
        /// scrub) leaves the clock running while the decoder seeks, so the first frame after it
        /// lands exactly as far behind as the landing took — 300 ms and more for an exact seek
        /// late in a GOP of 4K or 240 fps footage, on any machine. Read as overload, that lag
        /// sent the governor straight into a keyframe skim that held the picture until the next
        /// keyframe, more than a second and a half after an ordinary cut, where full decoding
        /// would have caught up in a few hundred milliseconds. So after every discontinuity (a
        /// seek, or the governor being suspended) the first lag measured becomes a floor that
        /// tracks the lag's minimum from then on, and the lag triggers need the lag above it by
        /// this much (tier 1) or <see cref="KeyOnlyReentryMarginTicks"/> (tier 2) — a decoder
        /// that is catching up never trips them, one losing ground still does. The floor is
        /// forgotten once the lag is back under <see cref="SkipExitLagTicks"/>.
        /// </summary>
        public long SkipLagGrowthTicks { get; init; } = 50 * Ms;

        /// <summary>The least time spent in <see cref="DecodeTier.SkipNonReference"/> before
        /// leaving it. Doubled (up to <see cref="SkipMaxDwellTicks"/>) on every re-entry within
        /// <see cref="ReentryWindowTicks"/> of the last exit, so a decoder that only keeps up
        /// while skipping settles into skipping instead of flapping in and out of it.</summary>
        public long SkipMinDwellTicks { get; init; } = 1000 * Ms;

        public long SkipMaxDwellTicks { get; init; } = 8000 * Ms;

        /// <summary>A re-entry this soon after the last exit counts as quick (see
        /// <see cref="SkipMinDwellTicks"/>). Long enough to catch a decoder a few percent short of
        /// realtime: from caught up (a frame queue ahead) to <see cref="SkipEnterLagTicks"/>
        /// behind takes it a couple of seconds.</summary>
        public long ReentryWindowTicks { get; init; } = 5000 * Ms;

        /// <summary>Enter <see cref="DecodeTier.KeyframesOnly"/> when the decoder is this far
        /// behind the playhead (wall time) — and the skim cannot hold the picture for longer than
        /// <see cref="KeyOnlyMaxHoldTicks"/>, and the lag has grown past its floor (see
        /// <see cref="SkipLagGrowthTicks"/>).</summary>
        public long KeyOnlyEnterLagTicks { get; init; } = 250 * Ms;

        /// <summary>
        /// The longest a keyframe skim may hold one picture on screen (wall time). A skim drops
        /// everything up to a keyframe, so if that keyframe lies ahead of the playhead the picture
        /// holds until the playhead gets there: up to one key interval divided by the playing speed
        /// — a whole 2 s GOP at 1x, ten seconds or the rest of the clip on imported media with a
        /// long GOP or a single keyframe. The governor knows the stream's key interval (see
        /// <see cref="DecodeGovernor.OnKeyPacket"/>), so it bounds the hold instead of hoping: it
        /// starts a skim only when even the farthest the next keyframe can be lands no more than
        /// this past the playhead, and keeps skimming past a keyframe only while the one after it
        /// would too. Otherwise it stays in (or resumes) <see cref="DecodeTier.SkipNonReference"/>,
        /// where the late frames it decodes are still presented — choppy and behind, but moving.
        /// Before two keyframes have been seen the interval is unknown and there is no skim.
        /// </summary>
        public long KeyOnlyMaxHoldTicks { get; init; } = 500 * Ms;

        /// <summary>A keyframe skim ends at the first key packet no further than this behind the
        /// playhead (wall time), or ahead of it. Not zero: from a keyframe a little behind,
        /// non-reference skipping catches up within a fraction of a second, while waiting for one
        /// at or past the playhead can mean skimming on for a whole GOP — at 1x, right after a fast
        /// speed item whose lag the decoder is still working off, two seconds of one held picture
        /// (measured: the keyframe at the item's end came out 120-200 ms behind). Kept under
        /// <see cref="KeyOnlyEnterLagTicks"/>, and see <see cref="KeyOnlyReentryGraceTicks"/>.
        /// (<see cref="KeyOnlyMaxHoldTicks"/> ends a skim sooner when the next key is far.)</summary>
        public long KeyOnlyExitLagTicks { get; init; } = 200 * Ms;

        /// <summary>After a keyframe skim ends, this long (wall time) must pass before the lag can
        /// start another. Resuming at a keyframe up to <see cref="KeyOnlyExitLagTicks"/> behind
        /// leaves little room under <see cref="KeyOnlyEnterLagTicks"/>, and a frame-threaded
        /// software decoder puts its first frame out only a few packets after the keyframe went
        /// in: an immediate second skim would throw the keyframe away with the rest of what is in
        /// flight (see <c>VideoDecodeWorker.DiscardInFlight</c>) and hold the picture until the
        /// next one — a GOP-long hold, the very thing the exit rule is there to avoid. (The
        /// GOP-tail cut needs no grace: it comes only once the next keyframe is due, a GOP of
        /// packets after the last.)</summary>
        public long KeyOnlyReentryGraceTicks { get; init; } = 250 * Ms;

        /// <summary>When the playhead's known speed has fallen to <see cref="KeyOnlyExitRateFraction"/>
        /// of the speed of the content the decoder has just been decoding, a keyframe skim ends at
        /// a key up to this far behind (instead of <see cref="KeyOnlyExitLagTicks"/>). That is the
        /// playhead having left a fast speed item while the decoder still works through the
        /// item's tail: from the keyframe at the item's end it covers the slower content several
        /// times faster than before, so it catches up quickly — where skimming on would hold that
        /// keyframe for a whole GOP of the slower playback (measured: 1.7 s on 4K 120 fps after
        /// a 10x item on two cores, the item's last keyframe coming out 220 ms behind).</summary>
        public long KeyOnlyDemandDropExitLagTicks { get; init; } = 500 * Ms;

        /// <summary>See <see cref="KeyOnlyDemandDropExitLagTicks"/>.</summary>
        public double KeyOnlyExitRateFraction { get; init; } = 0.5;

        /// <summary>A skim needs the lag this far past its floor (see
        /// <see cref="SkipLagGrowthTicks"/>): the decoder has to be losing ground, not just still
        /// behind. After a skim ends at a keyframe <c>L</c> behind, <c>L</c> is the floor, so the
        /// next skim needs the decoder to fall further behind from where it resumed.</summary>
        public long KeyOnlyReentryMarginTicks { get; init; } = 100 * Ms;

        /// <summary>
        /// The least lag (wall time) at which the rest of a GOP is cut once the next keyframe (a
        /// known one, never an estimated one) is already due — at or behind the playhead (see
        /// <see cref="DecodeGovernor"/>'s GOP-tail cut). Every frame the decoder would decode
        /// before that keyframe is late by then, so skipping straight to it costs no hold at all
        /// and takes the lag back to about nothing.
        /// Only the lag thresholds above made the decoder wait for that: a decoder 10-25% short
        /// of what non-reference skipping needs (hardware at 1440p 240 fps or 4K 120 fps under
        /// 8x) never lagged the 250 ms a skim needed inside an 8 s clip, and settled around it on
        /// a long one; one far short (two cores) oscillated around it. Not zero: a decoder that
        /// keeps up sits a frame queue ahead of the playhead, and one a frame or two behind for a
        /// moment would otherwise cut the last few frames of every GOP for nothing.
        /// </summary>
        public long KeyCutMinLagTicks { get; init; } = 30 * Ms;

        /// <summary>How many recent source-per-clock slopes the required-rate estimate takes the
        /// median of.</summary>
        public int RateWindow { get; init; } = 8;

        /// <summary>How many recent frame spacings (decoded in full) the observed source frame rate
        /// takes the median of. Wider than <see cref="RateWindow"/>: a frame-threaded software
        /// decoder still has up to a dozen frames in flight from before a tier change, whose
        /// spacing is the thinned one.</summary>
        public int SpacingWindow { get; init; } = 16;

        /// <summary>How many recent key intervals the hold bound (see
        /// <see cref="KeyOnlyMaxHoldTicks"/>) takes the largest of: x264's scene cuts key early,
        /// and one short interval must not hide that the GOP is long.</summary>
        public int KeyIntervalWindow { get; init; } = 4;

        /// <summary>Test/diagnostic: pins the tier whenever the governor is consulted (playing,
        /// pacing only), bypassing every threshold. Null = adaptive.</summary>
        public DecodeTier? ForcedTier { get; init; }
    }


    /// <summary>
    /// Decides, per packet, how much of the stream the decoder can afford to decode while playing
    /// (GitHub #187). Presentation-slot decimation (<see cref="PresentDecimator"/>) already throws
    /// away surplus frames before they cost a download, but they still cost their decode: a
    /// 180 fps recording under a 4x speed item asks for 720 source frames per wall second, more
    /// than a hardware decoder delivers at 1440p and far more than a laptop CPU does. Behind the
    /// clock for good, the decoder then shows frames later and later — the picture lags the
    /// playhead by seconds. The governor trades decode work for that lag in two tiers:
    ///
    /// <list type="number">
    /// <item><see cref="DecodeTier.SkipNonReference"/> when the required source rate R is at
    /// least <see cref="DecodeGovernorSettings.SkipRateFactor"/> times the presentation rate (the
    /// skipped frames could not have been shown anyway), or the decoder lags the playhead by more
    /// than <see cref="DecodeGovernorSettings.SkipEnterLagTicks"/>. Left with hysteresis: R and
    /// lag both well under their entry values, and a minimum dwell that backs off on quick
    /// re-entries.</item>
    /// <item><see cref="DecodeTier.KeyframesOnly"/> when the lag passes
    /// <see cref="DecodeGovernorSettings.KeyOnlyEnterLagTicks"/>: skimming keyframes is the only
    /// way left to catch up. Only when the skim cannot hold the picture for long, though: the
    /// stream's key interval, mapped through the timeline from the last keyframe, bounds how far
    /// past the playhead the next keyframe can be, and a skim that could hold one picture for more than
    /// <see cref="DecodeGovernorSettings.KeyOnlyMaxHoldTicks"/> is not started — a 2 s GOP at 1x
    /// needs the decoder over 1.5 s behind first, and a stream with one keyframe is never
    /// skimmed. Left only at a key packet, and only at the first one the skim has (nearly) caught
    /// up to: no more than <see cref="DecodeGovernorSettings.KeyOnlyExitLagTicks"/> behind the
    /// playhead, or ahead of it, or one whose successor would land too far past the playhead.
    /// That keyframe is where (tier 1) decoding can resume. Leaving at a key further behind would
    /// resume lagging and fall straight back; leaving at a later one (after a fixed dwell, say)
    /// would resume from a keyframe the decoder skimmed ahead to — up to a frame queue's worth of
    /// keyframes, seconds of source at a 2 s GOP — and the picture would hold keyframes until the
    /// playhead got there. Re-entry needs the lag to grow again, measured from that keyframe, and
    /// not before <see cref="DecodeGovernorSettings.KeyOnlyReentryGraceTicks"/> has passed, so the
    /// tiers cannot flap packet to packet: under a demand tier 1 cannot meet either, the pattern
    /// is a keyframe and as many frames after it as the decoder manages, once per GOP. A skim ends
    /// further behind (<see cref="DecodeGovernorSettings.KeyOnlyDemandDropExitLagTicks"/>) when
    /// the playhead plays far slower content than the decoder has just been decoding — it left a
    /// fast speed item whose tail the decoder is still working through.</item>
    /// <item>The GOP-tail cut, the same <see cref="DecodeTier.KeyframesOnly"/> tier entered
    /// early: when the next keyframe is already due — the caller maps where it is, and the
    /// playhead has reached that — while the decoder lags by more than
    /// <see cref="DecodeGovernorSettings.KeyCutMinLagTicks"/>, the rest of the GOP is dropped
    /// and decoding resumes at that keyframe (it is at most a little behind, so the skim ends
    /// right there). Nothing is held for it: every frame skipped was going to be late. Only
    /// where the next keyframe is known, though — the container's index lists it (see
    /// <see cref="OnKeyPacket"/>) — and never on the key interval's estimate: that is the
    /// longest of a few recent intervals, and a GOP longer than those (x264's scene cuts make
    /// them anything up to its keyint) would be cut a whole interval short of its keyframe,
    /// the picture standing still for the rest of it — seconds, from a decoder only 30 ms
    /// behind. (The lag-triggered skim above still starts on the estimate where there is no
    /// index; it takes a decoder far behind to start one.) It is what keeps the lag near zero
    /// on a decoder short of what tier 1 needs — it drops only the tail of each GOP the
    /// decoder could not have shown on time, where waiting for the lag triggers let the lag
    /// climb to them first (and back each GOP). No re-entry grace: the decoder has had the
    /// whole GOP's packets since the last keyframe. A landing floor (see
    /// <see cref="DecodeGovernorSettings.SkipLagGrowthTicks"/>) still excuses a seek's own lag,
    /// so a decoder working off a landing is left to catch up in full.</item>
    /// </list>
    ///
    /// R is source frames per wall second: the source frame rate times the effective speed, the
    /// latter estimated as the median slope of the last <see cref="DecodeGovernorSettings.RateWindow"/>
    /// decoded frames (source pts delta over clock-domain delta) times the clock rate. Slopes come
    /// only from pairs where both deltas are positive: the timeline map pins every frame it cannot
    /// place (past an out-point, inside a gap) to one seam instant, and a repeated span or a warp
    /// edit can step the clock domain backwards — neither says anything about the playing speed.
    /// The estimate is capped by the speed the player knows is in effect at the playhead, when it
    /// knows one: a slope read across a seam can come out arbitrarily steep. Pair slopes, not
    /// per-frame spacing, keep the estimate right while tiers thin the decoded frames. The source
    /// frame rate is the one observed in the decoded pts (median spacing while decoding in full),
    /// the container's nominal rate only until enough frames were seen: a container that
    /// over-reports its rate (a timebase guess like 1000 fps) would otherwise pin tier 1 for good
    /// on a clip that needs no thinning.
    ///
    /// Lag is the playhead minus the clock instant of the newest decoded frame, in wall time
    /// (divided by the clock rate). It is measured only while the governor is consulted; when it is
    /// not (paused, seeking, a step or a seek's frame owed, nothing of the lane at the playhead)
    /// the caller <see cref="Suspend"/>s it, which returns to <see cref="DecodeTier.Full"/> —
    /// every frame matters then — and forgets the decoder position. A frame the timeline map
    /// cannot place (pinned to the same seam instant as the frame before it) leaves the position
    /// unknown too: such frames are not behind the playhead, they are nowhere on it, and the
    /// decoder skims through them as fast as it decodes. Read as a position they pinned the lag to
    /// the seam while the playhead crossed a gap, which skimmed keyframes past the next clip's
    /// first frames and froze it for up to a GOP. A lag the decoder did not cause — the clock
    /// running on while a seek lands — is excused by a floor (see
    /// <see cref="DecodeGovernorSettings.SkipLagGrowthTicks"/>).
    ///
    /// Only parent pipes are governed: the tiers thin by the pipe's own load, which a person-matte
    /// pipe would not share (see <c>CompositionPlayer.BuildMattePipe</c>). No FFmpeg and no
    /// threads here; the decode thread owns one instance.
    /// </summary>
    internal sealed class DecodeGovernor
    {
        private const long None = long.MinValue;

        private readonly DecodeGovernorSettings _settings;
        private readonly double _nominalFps;
        private readonly double _maxPresentFps;

        // ring of recent source-per-clock slopes, and its median (NaN until one exists)
        private readonly double[] _slopes;
        private readonly double[] _scratch;
        private int _slopeCount, _slopeNext;
        private double _medianSlope = double.NaN;

        // ring of recent source spacings between consecutive frames decoded in full, and the
        // frame rate their median says (NaN until the ring is half full)
        private readonly long[] _spacings;
        private readonly long[] _spacingScratch;
        private int _spacingCount, _spacingNext;
        private double _observedFps = double.NaN;

        // ring of recent source intervals between consecutive key packets
        private readonly long[] _keyIntervals;
        private int _keyIntervalCount, _keyIntervalNext;
        private long _prevKeySrcTicks = None;
        private long _nextKeySrcTicks = None; // the keyframe after _prevKeySrcTicks, where the index names it
        private long _keyIntervalHint = None; // the container's, until the ring has one

        private long _prevSrcTicks = None;
        private long _prevClockTicks = None;

        /// <summary>The decoder's position: the clock instant of the newest decoded frame (or the
        /// keyframe decoding resumed at). None = unknown, which reads as no lag.</summary>
        private long _positionClockTicks = None;

        /// <summary>The least lag since the last discontinuity or skim exit (see
        /// <see cref="DecodeGovernorSettings.SkipLagGrowthTicks"/>); None = no floor, the lag
        /// triggers apply as they are. <see cref="_floorPending"/>: the next measured lag sets
        /// it.</summary>
        private long _lagFloor = None;
        private bool _floorPending;

        /// <summary>Whether <see cref="_lagFloor"/> is a landing's (set after a discontinuity)
        /// rather than where a skim resumed. Only a landing's excuses the GOP-tail cut: a skim's
        /// exit floor is there to stop the lag triggers re-entering a skim at once, which the cut —
        /// once per GOP, only when the next keyframe is due — cannot do anyway, and measured
        /// against it the cut waited for a further 50 ms of lag every other GOP.</summary>
        private bool _floorIsLanding;

        private DecodeTier _tier;
        private long _tierSinceWall;
        private long _skipDwell;
        private long _lastSkipExitWall = None;
        private long _lastKeyOnlyExitWall = None;

        /// <param name="sourceFps">The stream's nominal frame rate (the starting guess until the
        /// decoded pts show the real one).</param>
        /// <param name="maxPresentFps">Presentation slots per wall second; 0 (no cap) disables the
        /// rate trigger, leaving only the lag triggers.</param>
        public DecodeGovernor(DecodeGovernorSettings settings, double sourceFps, double maxPresentFps)
        {
            _settings = settings ?? DecodeGovernorSettings.Default;
            _nominalFps = sourceFps > 0 && double.IsFinite(sourceFps) ? sourceFps : 30;
            _maxPresentFps = maxPresentFps > 0 && double.IsFinite(maxPresentFps) ? maxPresentFps : 0;
            int window = Math.Max(1, _settings.RateWindow);
            _slopes = new double[window];
            _scratch = new double[window];
            int spacingWindow = Math.Max(1, _settings.SpacingWindow);
            _spacings = new long[spacingWindow];
            _spacingScratch = new long[spacingWindow];
            _keyIntervals = new long[Math.Max(1, _settings.KeyIntervalWindow)];
            _skipDwell = _settings.SkipMinDwellTicks;
        }

        public DecodeTier Tier => _tier;

        /// <summary>R at the last <see cref="Decide"/> (diagnostic).</summary>
        public double LastRequiredRate { get; private set; }

        /// <summary>The lag at the last <see cref="Decide"/>, wall ticks (diagnostic).</summary>
        public long LastLagTicks { get; private set; }

        /// <summary>The source frame rate R is computed from: the nominal one, unless the frames
        /// decoded in full have shown a rate more than 10% off it (the nominal one is exact for a
        /// constant-rate stream, where the observed spacing carries the pts' rounding).</summary>
        public double SourceFps => double.IsNaN(_observedFps) || Math.Abs(_observedFps / _nominalFps - 1) <= 0.1
            ? _nominalFps
            : _observedFps;

        /// <summary>The longest of the recent key intervals, source ticks; until two key packets
        /// of one serial were seen, the container's (see <see cref="SeedKeyInterval"/>), else
        /// None.</summary>
        public long KeyIntervalTicks
        {
            get
            {
                if (_keyIntervalCount == 0)
                    return _keyIntervalHint;
                long max = 0;
                for (int i = 0; i < _keyIntervalCount; i++)
                    max = Math.Max(max, _keyIntervals[i]);
                return max;
            }
        }

        /// <summary>The source instant of the last key packet seen (None before one, and after a
        /// discontinuity): the next key packet is at most <see cref="KeyIntervalTicks"/> after
        /// it — which the caller maps through the timeline to bound a skim's hold (see
        /// <see cref="Decide"/>).</summary>
        public long LastKeySrcTicks => _prevKeySrcTicks;

        /// <summary>The source instant of the keyframe after <see cref="LastKeySrcTicks"/>, where
        /// the caller knew it (see <see cref="OnKeyPacket"/>); None otherwise — the last keyframe
        /// of the stream, a container without an index, or after a discontinuity.</summary>
        public long NextKeySrcTicks => _nextKeySrcTicks;

        /// <summary>Records a decoded frame (kept or decimated): its source pts and its instant in
        /// the clock's domain. Call only while the governor is being consulted.</summary>
        public void OnFrame(long srcTicks, long clockTicks)
        {
            bool pinned = false;
            if (_prevSrcTicks != None)
            {
                long dSrc = srcTicks - _prevSrcTicks;
                long dClock = clockTicks - _prevClockTicks;
                if (dSrc > 0 && dClock > 0)
                    AddSlope(dSrc / (double)dClock);

                // only full decoding shows the stream's own spacing; the tiers thin it
                if (dSrc > 0 && _tier == DecodeTier.Full)
                    AddSpacing(dSrc);

                // new source at the same clock instant: the map pinned it to a seam
                pinned = dSrc > 0 && dClock == 0;
            }

            _prevSrcTicks = srcTicks;
            _prevClockTicks = clockTicks;
            _positionClockTicks = pinned ? None : clockTicks;
        }

        /// <summary>
        /// The key interval the container's index declares (source ticks; see
        /// <c>VideoDecodeWorker.IndexKeyIntervalTicks</c>), used until the stream has shown two
        /// key packets of its own. Without it the first GOP after opening — the whole of an 8x
        /// run through a short clip on two cores, where every keyframe is 250 ms of wall time
        /// apart — could not be skimmed, and the lag climbed past 400 ms before the second key
        /// packet arrived. (It bounds a skim's hold only; the GOP-tail cut goes by the keyframe
        /// the index names, see <see cref="OnKeyPacket"/>.) The packets' own intervals replace it
        /// as they come: an index can be coarse (Matroska cues every few GOPs), and the local GOP
        /// is what bounds a hold. Ignored unless positive.
        /// </summary>
        public void SeedKeyInterval(long ticks)
        {
            if (ticks > 0)
                _keyIntervalHint = ticks;
        }

        /// <summary>Records a key packet's source instant (None = it has none), whatever the tier
        /// and whether or not the governor is being consulted: the key interval is the stream's,
        /// not the playback's. <paramref name="nextKeySrcTicks"/> is the source instant of the
        /// keyframe after it when the caller knows it for a fact (the container's index lists
        /// both), None when it does not: only a known one lets the rest of a GOP be cut (see
        /// <see cref="Decide"/>).</summary>
        public void OnKeyPacket(long srcTicks, long nextKeySrcTicks = None)
        {
            _nextKeySrcTicks = srcTicks != None && nextKeySrcTicks > srcTicks ? nextKeySrcTicks : None;
            if (srcTicks == None)
                return;
            if (_prevKeySrcTicks != None && srcTicks > _prevKeySrcTicks)
            {
                _keyIntervals[_keyIntervalNext] = srcTicks - _prevKeySrcTicks;
                _keyIntervalNext = (_keyIntervalNext + 1) % _keyIntervals.Length;
                if (_keyIntervalCount < _keyIntervals.Length)
                    _keyIntervalCount++;
            }

            _prevKeySrcTicks = srcTicks;
        }

        private void AddSlope(double slope)
        {
            _slopes[_slopeNext] = slope;
            _slopeNext = (_slopeNext + 1) % _slopes.Length;
            if (_slopeCount < _slopes.Length)
                _slopeCount++;

            Array.Copy(_slopes, _scratch, _slopeCount);
            Array.Sort(_scratch, 0, _slopeCount);
            int mid = _slopeCount / 2;
            _medianSlope = _slopeCount % 2 == 1 ? _scratch[mid] : (_scratch[mid - 1] + _scratch[mid]) / 2;
        }

        private void AddSpacing(long spacing)
        {
            _spacings[_spacingNext] = spacing;
            _spacingNext = (_spacingNext + 1) % _spacings.Length;
            if (_spacingCount < _spacings.Length)
                _spacingCount++;
            if (_spacingCount < Math.Max(1, _spacings.Length / 2))
                return;

            Array.Copy(_spacings, _spacingScratch, _spacingCount);
            Array.Sort(_spacingScratch, 0, _spacingCount);
            int mid = _spacingCount / 2;
            double median = _spacingCount % 2 == 1
                ? _spacingScratch[mid]
                : (_spacingScratch[mid - 1] + _spacingScratch[mid]) / 2.0;
            _observedFps = TimeSpan.TicksPerSecond / median;
        }

        /// <summary>The source pts sequence broke (a seek adopted a new serial): the next frame
        /// pairs with nothing, the next key packet starts a new interval, and the decoder position
        /// is unknown until a frame arrives — whose lag then becomes the floor (see
        /// <see cref="DecodeGovernorSettings.SkipLagGrowthTicks"/>), since the clock may have run
        /// on while the seek landed. The slope, spacing and key-interval history stay: they
        /// describe the playing speed and the stream, not the position.</summary>
        public void Discontinuity()
        {
            ForgetPosition();
            _prevKeySrcTicks = None;
            _nextKeySrcTicks = None;
        }

        /// <summary>The governor is not being consulted (paused, seeking, a step or a seek's frame
        /// owed, nothing of the lane at the playhead): every frame matters, so back to
        /// <see cref="DecodeTier.Full"/>, and what the decoder does meanwhile says nothing about
        /// playing lag — the first lag measured once consulted again is a floor, like after a
        /// seek. Key packets keep counting: the packets are still the same serial's.</summary>
        public void Suspend()
        {
            _tier = DecodeTier.Full;
            ForgetPosition();
        }

        private void ForgetPosition()
        {
            _prevSrcTicks = None;
            _prevClockTicks = None;
            _positionClockTicks = None;
            _lagFloor = None;
            _floorPending = true;
            _floorIsLanding = true;
        }

        /// <summary>
        /// R, source frames per wall second: source fps × estimated source-per-clock slope ×
        /// clock rate, the slope capped at <paramref name="knownSlope"/> when that is a usable
        /// number (NaN = unknown). 0 when nothing is known yet.
        /// </summary>
        public double RequiredRate(double rate, double knownSlope)
        {
            double slope = double.IsNaN(_medianSlope) ? double.PositiveInfinity : _medianSlope;
            if (knownSlope >= 0 && double.IsFinite(knownSlope))
                slope = Math.Min(slope, knownSlope);
            if (double.IsInfinity(slope))
                return 0;
            return SourceFps * slope * (rate > 0 ? rate : 1.0);
        }

        /// <summary>How far the decoder's newest frame is behind the playhead, in wall ticks
        /// (negative = ahead); 0 when its position is unknown.</summary>
        public long LagTicks(long nowClockTicks, double rate)
        {
            if (_positionClockTicks == None)
                return 0;
            double r = rate > 0 ? rate : 1.0;
            return (long)((nowClockTicks - _positionClockTicks) / r);
        }

        /// <summary>
        /// The longest a skim could hold one picture (wall ticks): one key interval at the playing
        /// speed — <paramref name="knownSlope"/> when usable, else the estimated one, else 1x.
        /// <see cref="long.MaxValue"/> when the interval is unknown or the playhead consumes no
        /// source (a freeze).
        /// </summary>
        public long MaxSkimHoldTicks(double rate, double knownSlope)
        {
            long interval = KeyIntervalTicks;
            if (interval == None)
                return long.MaxValue;
            double slope = knownSlope >= 0 && double.IsFinite(knownSlope) ? knownSlope
                : !double.IsNaN(_medianSlope) ? _medianSlope : 1.0;
            if (slope <= 0)
                return long.MaxValue;
            double wall = interval / (slope * (rate > 0 ? rate : 1.0));
            return wall >= long.MaxValue / 2.0 ? long.MaxValue : (long)wall;
        }

        /// <summary>The latest clock instant the next keyframe after <paramref name="fromClockTicks"/>
        /// can have: <paramref name="mapped"/> when the caller mapped it (the timeline knows the
        /// speed of the content between here and there — the decoder may still be working through
        /// a fast item's tail while the playhead already plays at 1x), else one key interval on at
        /// the playhead's speed (see <see cref="MaxSkimHoldTicks"/>). None = unknown.</summary>
        private long NextKeyClockTicks(long mapped, long fromClockTicks, double rate, double knownSlope)
        {
            if (mapped != None)
                return mapped;
            if (fromClockTicks == None)
                return None;
            long hold = MaxSkimHoldTicks(rate, knownSlope);
            if (hold == long.MaxValue)
                return None;
            return fromClockTicks + (long)(hold * (rate > 0 ? rate : 1.0));
        }

        /// <summary>Whether a keyframe at <paramref name="nextKeyClockTicks"/> (None = unknown)
        /// lands no more than <see cref="DecodeGovernorSettings.KeyOnlyMaxHoldTicks"/> (wall)
        /// past the playhead.</summary>
        private bool HoldBounded(long nextKeyClockTicks, long nowClockTicks, double rate)
            => nextKeyClockTicks != None
               && (nextKeyClockTicks - nowClockTicks) / (rate > 0 ? rate : 1.0) <= _settings.KeyOnlyMaxHoldTicks;

        /// <summary>
        /// Decides the tier for the next packet.
        /// </summary>
        /// <param name="nowWallTicks">Monotonic wall time, ticks.</param>
        /// <param name="nowClockTicks">The playback clock's position.</param>
        /// <param name="rate">The playback clock's rate.</param>
        /// <param name="knownSlope">Source ticks per clock tick at the playhead, as the player
        /// knows it (NaN = unknown).</param>
        /// <param name="keyPacket">Whether the packet is a keyframe.</param>
        /// <param name="keyClockTicks">For a key packet, its instant in the clock's domain
        /// (MinValue = unknown, which never ends <see cref="DecodeTier.KeyframesOnly"/>).</param>
        /// <param name="nextKeyClockTicks">The clock instant of the next keyframe as the caller's
        /// timeline maps it: of <see cref="NextKeySrcTicks"/> where that is known, else of
        /// <see cref="LastKeySrcTicks"/> plus <see cref="KeyIntervalTicks"/> — an estimate of the
        /// latest it can be; MinValue = not mapped, estimated at the playhead's speed instead.</param>
        /// <param name="nextKeyKnown">Whether <paramref name="nextKeyClockTicks"/> is the mapped
        /// <see cref="NextKeySrcTicks"/> — a keyframe that is there, not an estimate. The GOP-tail
        /// cut needs it.</param>
        public DecodeTier Decide(long nowWallTicks, long nowClockTicks, double rate, double knownSlope,
            bool keyPacket, long keyClockTicks, long nextKeyClockTicks = None, bool nextKeyKnown = false)
        {
            double required = RequiredRate(rate, knownSlope);
            long lag = LagTicks(nowClockTicks, rate);
            LastRequiredRate = required;
            LastLagTicks = lag;

            if (_settings.ForcedTier is { } forced)
                return _tier = forced;

            UpdateFloor(lag);
            long growth = _lagFloor == None ? long.MaxValue : lag - _lagFloor;
            bool lagSkip = lag > _settings.SkipEnterLagTicks && growth > _settings.SkipLagGrowthTicks;
            bool lagSkim = lag > _settings.KeyOnlyEnterLagTicks && growth > _settings.KeyOnlyReentryMarginTicks
                           && HoldBounded(NextKeyClockTicks(nextKeyClockTicks, _positionClockTicks, rate, knownSlope),
                               nowClockTicks, rate);
            bool rateHigh = _maxPresentFps > 0 && required >= _settings.SkipRateFactor * _maxPresentFps;
            bool rateLow = _maxPresentFps <= 0 || required < _settings.SkipExitRateFactor * _maxPresentFps;

            // the GOP-tail cut: the next keyframe is already due, so everything before it would be
            // shown late — skip to it. Only on a keyframe known to be there (an estimated interval
            // can fall short of a long GOP, and the cut would then hold the picture to the real
            // keyframe, however far), mapped by the caller (an estimate at the playhead's speed
            // could put it early across a speed change) to an instant ahead of the decoder (the
            // map pins a keyframe outside the clip to a seam, which can be one the playhead
            // passed long ago), and past a landing floor like the other lag triggers.
            bool keyDue = nextKeyKnown && nextKeyClockTicks != None && nextKeyClockTicks <= nowClockTicks
                          && _positionClockTicks != None && nextKeyClockTicks > _positionClockTicks
                          && lag > _settings.KeyCutMinLagTicks
                          && (!_floorIsLanding || growth > _settings.SkipLagGrowthTicks);

            switch (_tier)
            {
                case DecodeTier.Full:
                    if (keyDue)
                        Enter(DecodeTier.KeyframesOnly, nowWallTicks);
                    else if (lagSkim)
                        TryEnterKeyOnly(nowWallTicks);
                    else if (rateHigh || lagSkip)
                        EnterSkip(nowWallTicks);
                    break;

                case DecodeTier.SkipNonReference:
                    if (keyDue)
                    {
                        Enter(DecodeTier.KeyframesOnly, nowWallTicks);
                    }
                    else if (lagSkim)
                    {
                        TryEnterKeyOnly(nowWallTicks);
                    }
                    else if (rateLow && lag <= _settings.SkipExitLagTicks
                             && nowWallTicks - _tierSinceWall >= _skipDwell)
                    {
                        _tier = DecodeTier.Full;
                        _lastSkipExitWall = nowWallTicks;
                    }
                    break;

                case DecodeTier.KeyframesOnly:
                    if (!keyPacket || keyClockTicks == None)
                        break;
                    double keyLag = (nowClockTicks - keyClockTicks) / (rate > 0 ? rate : 1.0);
                    // the playhead now plays much slower content than the decoder's recent frames:
                    // it will speed through what is left and catch up from further behind
                    bool demandDropped = knownSlope >= 0 && double.IsFinite(knownSlope) && !double.IsNaN(_medianSlope)
                                         && knownSlope <= _settings.KeyOnlyExitRateFraction * _medianSlope;
                    bool caughtUp = keyLag <= (demandDropped ? _settings.KeyOnlyDemandDropExitLagTicks : _settings.KeyOnlyExitLagTicks);
                    // skimming past this key would wait for the next, which could land too far
                    // past the playhead: the picture would hold until it got there
                    bool nextTooFar = !HoldBounded(NextKeyClockTicks(nextKeyClockTicks, keyClockTicks, rate, knownSlope),
                        nowClockTicks, rate);
                    if (caughtUp || nextTooFar)
                    {
                        // resume decoding at this keyframe. It IS the decoder's position from here
                        // on — the last skimmed keyframe further behind would read as lag and send
                        // it straight back — and its lag the floor the next skim must grow from.
                        Enter(DecodeTier.SkipNonReference, nowWallTicks);
                        _positionClockTicks = keyClockTicks;
                        _lastKeyOnlyExitWall = nowWallTicks;
                        _lagFloor = (long)keyLag;
                        _floorPending = false;
                        _floorIsLanding = false;
                    }
                    break;
            }

            return _tier;
        }

        /// <summary>Sets the floor from the first lag measured after a discontinuity, lowers it to
        /// the lag's minimum, and forgets it once the decoder has caught up (see
        /// <see cref="DecodeGovernorSettings.SkipLagGrowthTicks"/>).</summary>
        private void UpdateFloor(long lag)
        {
            if (_positionClockTicks == None)
                return; // no lag measured yet: the floor waits for one

            if (_floorPending)
            {
                _floorPending = false;
                _lagFloor = lag;
            }

            if (_lagFloor == None)
                return;
            if (lag <= _settings.SkipExitLagTicks)
                _lagFloor = None;
            else if (lag < _lagFloor)
                _lagFloor = lag;
        }

        private void Enter(DecodeTier tier, long nowWallTicks)
        {
            _tier = tier;
            _tierSinceWall = nowWallTicks;
        }

        /// <summary>Starts a keyframe skim unless one ended within the re-entry grace (see
        /// <see cref="DecodeGovernorSettings.KeyOnlyReentryGraceTicks"/>); the tier is then left
        /// as it is (tier 1 at most, by the lag rule that asked).</summary>
        private void TryEnterKeyOnly(long nowWallTicks)
        {
            if (_lastKeyOnlyExitWall != None
                && nowWallTicks - _lastKeyOnlyExitWall < _settings.KeyOnlyReentryGraceTicks)
            {
                if (_tier == DecodeTier.Full)
                    EnterSkip(nowWallTicks);
                return;
            }

            Enter(DecodeTier.KeyframesOnly, nowWallTicks);
        }

        private void EnterSkip(long nowWallTicks)
        {
            // a re-entry soon after leaving means the decoder only keeps up while skipping: stay
            // longer each time rather than flap
            bool quickReentry = _lastSkipExitWall != None
                                && nowWallTicks - _lastSkipExitWall < _settings.ReentryWindowTicks;
            _skipDwell = quickReentry
                ? Math.Min(_skipDwell * 2, Math.Max(_settings.SkipMaxDwellTicks, _settings.SkipMinDwellTicks))
                : _settings.SkipMinDwellTicks;
            Enter(DecodeTier.SkipNonReference, nowWallTicks);
        }
    }
}
