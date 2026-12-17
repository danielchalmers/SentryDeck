using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Serilog;

namespace SentryDeck;

/// <summary>
/// Builds per-camera ffconcat playlists on disk so a whole clip can be opened by FFmpeg's concat demuxer in one go.
/// </summary>
public partial class FfconcatMediaSourceBuilder : IClipMediaSourceBuilder
{
    private static readonly string DefaultPlaylistDirectory =
        Path.Combine(Path.GetTempPath(), "SentryDeck", "playlists");

    // A folder renamed without a date keeps its whole name as the clip name, and a long one would push the playlist file names past the 255-character limit, so the clip could not open.
    // The name only helps someone reading the playlist folder or the log; the path hash is what keeps clips apart, so capping it costs nothing.
    private const int MaxClipNameLengthInFileName = 64;

    /// <summary>
    /// Where the generated .ffconcat playlists are written.
    /// The app shares one directory and reuses each clip's file name across sessions, so the folder stays bounded; tests override it with a directory of their own because their fixture clips live under a fresh GUID root every run and would otherwise leave a permanent file behind for each one.
    /// </summary>
    internal string PlaylistDirectory { get; init; } = DefaultPlaylistDirectory;

    /// <summary>
    /// Flyleaf can seek a standalone MP4 even when FFmpeg's concat demuxer rejects seeks in the same recording.
    /// Playlist-only callers keep the original output format.
    /// </summary>
    public bool OpenSingleFilesDirectly { get; init; }

    public ClipMediaSource Build(CamClip clip, IReadOnlySet<int> excludedChunkIndices = null) =>
        Build(clip, excludedChunkIndices, CancellationToken.None);

    public ClipMediaSource Build(CamClip clip, IReadOnlySet<int> excludedChunkIndices, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(clip);

        token.ThrowIfCancellationRequested();

        // A fallback reference camera can send the same files through both passes.
        // Keep failures local to this build so recovery always retries them.
        var probes = new Dictionary<string, TimeSpan?>();
        TimeSpan? Probe(string path)
        {
            token.ThrowIfCancellationRequested();
            if (!probes.TryGetValue(path, out var value))
                probes[path] = value = Mp4DurationReader.TryReadChunkDuration(path);
            return value;
        }

        // Keep one clock for the whole clip.
        // Switching clocks per chunk would shift later footage onto an earlier camera's gap.
        var candidates = Enumerable.Range(0, clip.Chunks.Count)
            .Where(index => excludedChunkIndices?.Contains(index) != true)
            .ToList();
        var includedIndices = new List<int>();
        var chunkDurations = new List<TimeSpan>();
        var referenceCamera = CameraNames.Front;
        foreach (var camera in CameraNames.All)
        {
            var indices = new List<int>();
            var durations = new List<TimeSpan>();
            foreach (var index in candidates)
            {
                if (clip.Chunks[index].Files.TryGetValue(camera, out var file)
                    && Probe(file.FullPath) is { } chunkDuration)
                {
                    indices.Add(index);
                    durations.Add(chunkDuration);
                }
            }

            // CameraNames.All puts front first, so it wins ties and a healthy front needs no further search.
            if (indices.Count > includedIndices.Count)
            {
                referenceCamera = camera;
                includedIndices = indices;
                chunkDurations = durations;
            }

            if (indices.Count == candidates.Count)
                break;
        }

        var autoExcludedIndices = candidates.Except(includedIndices).ToList();
        var chunkStarts = new List<TimeSpan>(chunkDurations.Count);
        var runningStart = TimeSpan.Zero;
        foreach (var chunkDuration in chunkDurations)
        {
            chunkStarts.Add(runningStart);
            runningStart += chunkDuration;
        }

        var playlistPaths = new Dictionary<string, string>();
        var cameraDurations = new Dictionary<string, TimeSpan>();

        // Distinct clips can share a display name; only the folder path is unique per clip, so it is hashed into the filename to keep two clips (built concurrently or not) from clobbering each other's playlists.
        // Must stay deterministic per clip: rebuilds overwrite in place.
        string clipToken = null;

        // Build a playlist for every camera actually present in the clip -- not a fixed known set -- so HW4 B-pillar cameras (and any future camera) are surfaced instead of silently dropped.
        var camerasPresent = includedIndices
            .SelectMany(index => clip.Chunks[index].Files.Keys)
            .Distinct()
            .OrderBy(camera => camera, StringComparer.Ordinal);

        foreach (var camera in camerasPresent)
        {
            // A camera absent from the first included chunk is omitted entirely (the playlist must start at the shared timeline's origin); one that drops out later truncates below.
            if (includedIndices.Count == 0 || !clip.Chunks[includedIndices[0]].Files.ContainsKey(camera))
            {
                continue;
            }

            var entries = new List<(string FilePath, TimeSpan Duration)>();
            for (var i = 0; i < includedIndices.Count; i++)
            {
                if (!clip.Chunks[includedIndices[i]].Files.TryGetValue(camera, out var file))
                {
                    break;
                }

                // An unreadable side file is treated exactly like a missing one: this camera's playlist truncates here.
                if (camera != referenceCamera && Probe(file.FullPath) is null)
                {
                    Log.Warning(
                        "Side camera file has no readable duration (likely corrupt/truncated); truncating that camera's playlist. Camera={Camera}; File={File}",
                        camera,
                        file.FullPath);
                    break;
                }

                entries.Add((file.FullPath, chunkDurations[i]));
            }

            // A camera whose first included file is unreadable ends up with nothing to play, so it is omitted entirely just like one missing from that chunk (the guard above).
            // Registering a header-only playlist would advertise a camera that cannot be opened, hiding the actionable "no footage" message behind an FFmpeg failure at play time.
            if (entries.Count == 0)
            {
                continue;
            }

            if (OpenSingleFilesDirectly && entries.Count == 1)
            {
                playlistPaths[camera] = entries[0].FilePath;
            }
            else
            {
                if (clipToken is null)
                {
                    Directory.CreateDirectory(PlaylistDirectory);
                    clipToken = $"{SanitizeForFileName(clip.Name)}-{HashForFileName(clip.FullPath)}";
                }

                var playlistPath = Path.Combine(PlaylistDirectory, $"{clipToken}-{camera}.ffconcat");
                WritePlaylist(playlistPath, entries);
                playlistPaths[camera] = playlistPath;
            }

            // Every entry but the last starts on the shared timeline, so only the last file's own length decides where this camera's footage runs out.
            var lastFileDuration = probes[entries[^1].FilePath].Value;
            cameraDurations[camera] = chunkStarts[entries.Count - 1] + lastFileDuration;
        }

        var duration = chunkStarts.Count == 0
            ? TimeSpan.Zero
            : chunkStarts[^1] + chunkDurations[^1];

        var chunkTimestamps = includedIndices.Select(index => clip.Chunks[index].Timestamp).ToList();

        // The clip's ORIGINAL start (even if that chunk was excluded), so ToMediaTime can tell an event inside excluded leading footage (snap to media time zero) from pre-clip clock skew.
        DateTime? clipStartTimestamp = clip.Chunks.Count > 0 ? clip.Chunks[0].Timestamp : null;

        return new ClipMediaSource(duration, chunkStarts, playlistPaths, autoExcludedIndices, chunkTimestamps, chunkDurations, clipStartTimestamp, cameraDurations, referenceCamera);
    }

    private static void WritePlaylist(string path, IReadOnlyList<(string FilePath, TimeSpan Duration)> entries)
    {
        var builder = new StringBuilder();
        builder.AppendLine("ffconcat version 1.0");

        for (var i = 0; i < entries.Count; i++)
        {
            var (filePath, duration) = entries[i];
            var seconds = duration.TotalSeconds.ToString("F6", CultureInfo.InvariantCulture);
            builder.Append("file '").Append(EscapeConcatPath(filePath)).AppendLine("'");
            builder.Append("duration ").AppendLine(seconds);

            // Duration positions the next file but does not stop a longer camera track from playing across that boundary.
            // The final file has no successor and keeps its own end.
            if (i < entries.Count - 1)
                builder.Append("outpoint ").AppendLine(seconds);
        }

        File.WriteAllText(path, builder.ToString());
    }

    internal static string EscapeConcatPath(string path)
    {
        return path.Replace('\\', '/').Replace("'", "'\\''");
    }

    private static string HashForFileName(string path)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(path ?? string.Empty));
        return Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    private static string SanitizeForFileName(string name)
    {
        var sanitized = InvalidFileNameCharsRegex().Replace(name ?? string.Empty, "_");
        if (sanitized.Length > MaxClipNameLengthInFileName)
        {
            sanitized = sanitized[..MaxClipNameLengthInFileName];
        }

        return string.IsNullOrEmpty(sanitized) ? "clip" : sanitized;
    }

    [GeneratedRegex(@"[^a-zA-Z0-9_-]+")]
    private static partial Regex InvalidFileNameCharsRegex();
}
