using System;

namespace Prisc.VideoSDK.Playback
{
    /// <summary>Per-video-track interval statistics (interval = time between GetStatistics calls).</summary>
    public sealed class TrackStatistics
    {
        public bool IsHardware { get; init; }
        public int SourceWidth { get; init; }
        public int SourceHeight { get; init; }
        /// <summary>Average avcodec decode time per frame over the interval, in ms.</summary>
        public double DecodeMsPerFrame { get; init; }
        /// <summary>Average GPU→CPU download time per downloaded frame, in ms (0 for software). Per
        /// download, not per decoded frame: decimation discards most frames of a high-rate source
        /// before any download, so averaging over <see cref="DecodedInInterval"/> would understate
        /// what one download costs by that ratio. Total download time over the interval is this
        /// × <see cref="DownloadedInInterval"/>.</summary>
        public double TransferMsPerFrame { get; init; }
        /// <summary>Average sws_scale (to BGRA, at presented size) time per frame, in ms.</summary>
        public double ConvertMsPerFrame { get; init; }
        /// <summary>Frames actually handed to the sink over the interval / interval seconds.</summary>
        public double PresentedFps { get; init; }
        public long DecodedInInterval { get; init; }
        /// <summary>Hardware frames downloaded GPU→CPU over the interval (0 for software). Below
        /// <see cref="DecodedInInterval"/> by however many frames decimation discarded first.</summary>
        public long DownloadedInInterval { get; init; }
        /// <summary>Decoded frames discarded over the interval before download or queueing,
        /// because their presentation slot already had a frame (see
        /// <see cref="VideoOpenOptions.MaxPresentFps"/>).</summary>
        public long DecimatedInInterval { get; init; }
        /// <summary>Packets the decode governor dropped unsent over the interval while it skimmed
        /// keyframes only (see <see cref="GovernorTier"/>).</summary>
        public long PacketsSkippedInInterval { get; init; }
        /// <summary>The highest decode-governor tier applied over the interval: 0 = full decode,
        /// 1 = non-reference frames skipped, 2 = keyframes only. The governor thins decoding only
        /// while playing, when the source rate the playhead demands outruns what can be shown or
        /// the decoder falls behind the clock.</summary>
        public int GovernorTier { get; init; }
        public long PresentedInInterval { get; init; }
        /// <summary>Cumulative frames dropped for being late.</summary>
        public long DroppedTotal { get; init; }
        public int FrameQueueDepth { get; init; }
    }

    public sealed class PlaybackStatistics
    {
        public TrackStatistics[] Video { get; init; } = Array.Empty<TrackStatistics>();
        /// <summary>Seconds of decoded audio waiting in the ring buffer.</summary>
        public double AudioBufferedSeconds { get; init; }
        public bool HasAudio { get; init; }
    }
}
