using Serilog;

namespace SentryDeck;

/// <summary>
/// Synchronized camera files recorded at the same timestamp.
/// </summary>
public record class CamChunk
{
    /// <summary>
    /// Timestamp shared by the files in this chunk.
    /// </summary>
    public DateTime Timestamp { get; private init; }

    /// <summary>
    /// Files keyed by Tesla camera name.
    /// </summary>
    public IReadOnlyDictionary<string, CamFile> Files { get; private init; }

    public CamChunk(DateTime timestamp, IEnumerable<CamFile> files)
    {
        Timestamp = timestamp;
        Files = BuildFileMap(files);
    }

    // Keyed by camera name, one file per camera.
    // Several files can claim one camera at a timestamp: numbered copies ("front-2.mp4") left by copying a drive, or a rear_view -> back alias collision.
    // An unguarded ToDictionary would throw, and since CamClip.TryMap swallows that, the WHOLE clip folder would be silently dropped.
    // The first playable file wins, originals before copies.
    // A copied or merged drive can hold a truncated original beside an intact copy, and the player drops a file it can't play, so going by name alone would lose footage that is on disk.
    // When nothing is playable, the original wins unless it's empty and a copy isn't; ties keep enumeration order.
    private static IReadOnlyDictionary<string, CamFile> BuildFileMap(IEnumerable<CamFile> files)
    {
        var map = new Dictionary<string, CamFile>();
        Dictionary<string, Lazy<CamFile>> copies = null;

        foreach (var group in files.GroupBy(file => file.Camera))
        {
            map[group.Key] = group.First();
            if (group.Count() == 1)
                continue;

            // A merged backup can contain thousands of copies.
            // Only probe the cameras needed for a duration estimate or playback.
            var candidates = group.OrderBy(file => file.CopyNumber).ToArray();
            copies ??= [];
            copies[group.Key] = new(() => ChooseFile(candidates));
        }

        return copies is null ? map : new CameraFiles(map, copies);
    }

    private static CamFile ChooseFile(CamFile[] candidates)
    {
        var chosen = candidates.FirstOrDefault(file => Mp4DurationReader.TryReadChunkDuration(file.FullPath) is not null)
            ?? candidates.FirstOrDefault(file => !IsEmpty(file))
            ?? candidates[0];

        Log.Debug(
            "Several files for one camera at one timestamp; using one and ignoring the rest. Camera={Camera}; Timestamp={Timestamp}; Using={UsedPath}; Ignored={IgnoredPaths}",
            chosen.Camera,
            chosen.Timestamp,
            chosen.FullPath,
            candidates.Where(file => !ReferenceEquals(file, chosen)).Select(file => file.FullPath).ToArray());
        return chosen;
    }

    // Camera availability is queried on the UI thread.
    // Only reading a value may touch the disk.
    private sealed class CameraFiles(Dictionary<string, CamFile> files, Dictionary<string, Lazy<CamFile>> copies)
        : IReadOnlyDictionary<string, CamFile>
    {
        public int Count => files.Count;
        public IEnumerable<string> Keys => files.Keys;
        public IEnumerable<CamFile> Values => Keys.Select(key => this[key]);
        public bool ContainsKey(string key) => files.ContainsKey(key);
        public CamFile this[string key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException();

        public bool TryGetValue(string key, out CamFile value)
        {
            if (!files.TryGetValue(key, out value))
                return false;

            if (copies.TryGetValue(key, out var copy))
                value = copy.Value;
            return true;
        }

        public IEnumerator<KeyValuePair<string, CamFile>> GetEnumerator() =>
            Keys.Select(key => KeyValuePair.Create(key, this[key])).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static bool IsEmpty(CamFile file)
    {
        try
        {
            var info = new FileInfo(file.FullPath);
            return info.Exists && info.Length == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Groups valid media files by timestamp and keeps chunks with a supported camera.
    /// </summary>
    public static IReadOnlyList<CamChunk> Map(string directory)
    {
        return Map(CamFile.FindFiles(directory));
    }

    internal static IReadOnlyList<CamChunk> Map(IEnumerable<CamFile> files)
    {
        return files
            .GroupBy(f => f.Timestamp)
            .Where(g => g.Any(file => CameraNames.All.Contains(file.Camera)))
            .OrderBy(g => g.Key)
            .Select(g => new CamChunk(g.Key, g))
            .ToList();
    }

    public override string ToString() => $"{Timestamp}";
}
