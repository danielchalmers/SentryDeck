namespace SentryDeck;

/// <summary>
/// Per-camera ffconcat playlists covering an entire clip, so playback can flow continuously across chunk boundaries without reopening media.
/// <see cref="AutoExcludedChunkIndices"/> lists original chunk indices the builder dropped on its own (reference file unreadable), beyond any caller-supplied exclusions, so callers can keep their position-to-chunk mapping in sync with the shrunken timeline.
/// </summary>
/// <remarks>
/// Playback concatenates the included chunks back-to-back, so media time is NOT proportional to wall-clock time whenever chunks were skipped (deleted/corrupt/excluded/Sentry idle periods): media time simply has no gap where wall-clock time does.
/// <see cref="ChunkTimestamps"/> and <see cref="ChunkDurations"/> (parallel to <see cref="ChunkStarts"/>) record each included chunk's real wall-clock timestamp and probed duration, so callers can map between the two clocks via <see cref="ToMediaTime"/> and <see cref="GapPositions"/>.
/// </remarks>
public sealed record class ClipMediaSource(
    TimeSpan Duration,
    IReadOnlyList<TimeSpan> ChunkStarts,
    IReadOnlyDictionary<string, string> CameraPlaylistPaths,
    IReadOnlyList<int> AutoExcludedChunkIndices,
    IReadOnlyList<DateTime> ChunkTimestamps = null,
    IReadOnlyList<TimeSpan> ChunkDurations = null,
    DateTime? ClipStartTimestamp = null,
    IReadOnlyDictionary<string, TimeSpan> CameraDurations = null,
    string ReferenceCamera = CameraNames.Front)
{
    /// <summary>
    /// How large a wall-clock gap between consecutive included chunks must be before it counts as a real discontinuity worth marking on the timeline, rather than the normal small skew between a chunk's nominal timestamp and the previous chunk's probed end.
    /// </summary>
    public static readonly TimeSpan GapThreshold = TimeSpan.FromSeconds(5);

    private IReadOnlyList<DateTime> ChunkTimestamps { get; } = ChunkTimestamps ?? [];

    private IReadOnlyList<TimeSpan> ChunkDurations { get; } = ChunkDurations ?? [];

    private IReadOnlyDictionary<string, TimeSpan> CameraDurations { get; } = CameraDurations ?? new Dictionary<string, TimeSpan>();

    /// <summary>
    /// How far into the shared timeline <paramref name="camera"/>'s own footage runs, which can be short of <see cref="Duration"/>.
    /// A missing or unreadable later file truncates that camera's playlist, and Tesla's side files often stop a few hundred milliseconds before the front file of the same minute.
    /// A player seeked past the end of its own footage has no frame to land on, so callers need this per camera rather than the shared <see cref="Duration"/>.
    /// Falls back to <see cref="Duration"/> for a camera the builder didn't measure.
    /// </summary>
    public TimeSpan DurationOf(string camera) =>
        camera is not null && CameraDurations.TryGetValue(camera, out var duration) ? duration : Duration;

    /// <summary>
    /// Media-time positions where the preceding wall-clock gap between chunks exceeds <see cref="GapThreshold"/> -- i.e. where playback jumps forward in time even though it plays through with no visible stall.
    /// Empty for a clip with no gaps (or fewer than two chunks, or when timestamp/duration data wasn't supplied).
    /// </summary>
    public IReadOnlyList<TimeSpan> GapPositions
    {
        get
        {
            if (ChunkTimestamps.Count < 2 || ChunkStarts.Count != ChunkTimestamps.Count || ChunkDurations.Count != ChunkTimestamps.Count)
            {
                return [];
            }

            var positions = new List<TimeSpan>();

            for (var i = 1; i < ChunkTimestamps.Count; i++)
            {
                var previousChunkEnd = ChunkTimestamps[i - 1] + ChunkDurations[i - 1];
                var gap = ChunkTimestamps[i] - previousChunkEnd;

                if (gap > GapThreshold)
                {
                    positions.Add(ChunkStarts[i]);
                }
            }

            return positions;
        }
    }

    /// <summary>
    /// Maps a wall-clock instant to the corresponding media-time position, or null when it falls outside the clip entirely (before the clip's original start or more than <see cref="GapThreshold"/> after the last chunk's probed end).
    /// An instant within <see cref="GapThreshold"/> after the last chunk's probed end maps to the end of the footage, since that is where Tesla's whole-second timestamps put a saved clip's own event.
    /// An instant that falls inside a gap between chunks (deleted/corrupt/excluded footage, or a Sentry idle period) has no media time of its own -- since playback skips straight over the gap, this returns the position of the chunk that resumes right after it, which is the first media time where footage anywhere near that moment is visible.
    /// This mirrors the existing "jump to event" behavior of landing on the nearest available frame rather than refusing to show a marker at all.
    /// A leading gap gets the same treatment: an instant inside excluded leading footage (at or after <see cref="ClipStartTimestamp"/> but before the first included chunk) snaps forward to media time zero.
    /// Without a <see cref="ClipStartTimestamp"/>, anything before the first included chunk maps to null.
    /// </summary>
    public TimeSpan? ToMediaTime(DateTime wallClock)
    {
        if (ChunkTimestamps.Count == 0 || ChunkStarts.Count != ChunkTimestamps.Count || ChunkDurations.Count != ChunkTimestamps.Count)
        {
            return null;
        }

        if (wallClock < ChunkTimestamps[0])
        {
            // Before the first INCLUDED chunk.
            // If the instant still lies within the clip's original span (its leading chunks were excluded as corrupt/unreadable), it sits in a leading gap: snap forward to where the surviving footage begins, exactly like a mid-clip gap.
            // Earlier than the clip ever recorded is clock skew and stays unmapped.
            return ClipStartTimestamp is { } clipStart && wallClock >= clipStart ? ChunkStarts[0] : null;
        }

        for (var i = 0; i < ChunkTimestamps.Count; i++)
        {
            var chunkStart = ChunkTimestamps[i];
            var chunkEnd = chunkStart + ChunkDurations[i];

            if (wallClock < chunkStart)
            {
                // Inside the gap before this chunk: snap forward to where footage resumes.
                return ChunkStarts[i];
            }

            if (wallClock < chunkEnd)
            {
                return ChunkStarts[i] + (wallClock - chunkStart);
            }
        }

        var lastIndex = ChunkTimestamps.Count - 1;
        var lastChunkEnd = ChunkTimestamps[lastIndex] + ChunkDurations[lastIndex];

        // Tesla stamps event.json at the save moment, and both it and the chunk file names are truncated to whole seconds, so a saved clip's event lands up to about 2 s past the probed end as often as just inside it.
        // Treating that ordinary skew as outside the clip would cost the clip its event marker, its event start position and Save event clip.
        // Anything later than GapThreshold is footage that was never saved, so it stays unmapped.
        return wallClock - lastChunkEnd <= GapThreshold ? ChunkStarts[lastIndex] + ChunkDurations[lastIndex] : null;
    }

    /// <summary>
    /// Maps a media-time range onto the included chunks: one segment per chunk the (clamped) range overlaps, identified by the chunk's wall-clock timestamp.
    /// <see cref="ClipTrimSegment.InPoint"/> and <see cref="ClipTrimSegment.OutPoint"/> are offsets within that chunk, null when the range covers the chunk from its start / to its end.
    /// Empty when the range is empty, lies entirely outside the clip, or timestamp/duration data wasn't supplied.
    /// </summary>
    public IReadOnlyList<ClipTrimSegment> GetTrimSegments(TimeSpan start, TimeSpan end)
    {
        if (ChunkTimestamps.Count == 0 || ChunkStarts.Count != ChunkTimestamps.Count || ChunkDurations.Count != ChunkTimestamps.Count)
        {
            return [];
        }

        if (start < TimeSpan.Zero)
        {
            start = TimeSpan.Zero;
        }

        if (end > Duration)
        {
            end = Duration;
        }

        if (end <= start)
        {
            return [];
        }

        var segments = new List<ClipTrimSegment>();

        for (var i = 0; i < ChunkStarts.Count; i++)
        {
            var chunkStart = ChunkStarts[i];
            var chunkEnd = chunkStart + ChunkDurations[i];

            if (chunkEnd <= start || chunkStart >= end)
            {
                continue;
            }

            TimeSpan? inPoint = start > chunkStart ? start - chunkStart : null;
            TimeSpan? outPoint = end < chunkEnd ? end - chunkStart : null;
            segments.Add(new ClipTrimSegment(ChunkTimestamps[i], inPoint, outPoint));
        }

        return segments;
    }
}

/// <summary>
/// One chunk's share of a trimmed media-time range: the chunk (by wall-clock timestamp, the stable key back into <see cref="CamClip.Chunks"/>) plus the optional in/out offsets within it.
/// </summary>
public sealed record class ClipTrimSegment(DateTime ChunkTimestamp, TimeSpan? InPoint, TimeSpan? OutPoint);

/// <summary>
/// Builds a <see cref="ClipMediaSource"/> for a clip.
/// </summary>
public interface IClipMediaSourceBuilder
{
    /// <summary>
    /// Builds the media source for a clip, optionally skipping chunks (by their index in <see cref="CamClip.Chunks"/>) that are known to be corrupt or unreadable.
    /// Excluded chunks contribute no playlist entries, duration, or <see cref="ClipMediaSource.ChunkStarts"/> entry for any camera, so the timeline simply shrinks and all cameras stay in sync.
    /// </summary>
    ClipMediaSource Build(CamClip clip, IReadOnlySet<int> excludedChunkIndices = null);

    ClipMediaSource Build(CamClip clip, IReadOnlySet<int> excludedChunkIndices, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Build(clip, excludedChunkIndices);
    }
}
