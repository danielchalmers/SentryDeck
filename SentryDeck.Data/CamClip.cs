using System.Globalization;
using System.IO.Enumeration;
using System.Text.RegularExpressions;
using Serilog;

namespace SentryDeck;

/// <summary>
/// A folder containing chunks that make up one continuous dashcam clip.
/// </summary>
public partial record class CamClip
{
    /// <summary>
    /// Full path to the clip folder.
    /// </summary>
    public string FullPath { get; private init; }

    /// <summary>
    /// Display name from the folder name or parsed timestamp.
    /// </summary>
    public string Name { get; private init; }

    /// <summary>
    /// Timestamp parsed from the folder name or event metadata when available.
    /// </summary>
    public DateTime Timestamp { get; private init; }

    /// <summary>
    /// Ordered chunks in this clip.
    /// </summary>
    public IReadOnlyList<CamChunk> Chunks { get; private init; }

    /// <summary>
    /// Optional event metadata for this clip.
    /// </summary>
    public CamEvent Event { get; private init; }

    /// <summary>
    /// Path to the thumbnail image for this clip.
    /// </summary>
    public string ThumbnailPath { get; private init; }

    /// <summary>
    /// Rough length of the footage for the clip list, known before any media is opened.
    /// A scanned clip counts its final chunk, and any chunk whose successor doesn't start about a minute later, at its recorded length; otherwise every chunk counts as <see cref="ClipTimeline.EstimatedChunkSeconds"/>.
    /// </summary>
    public TimeSpan EstimatedDuration { get; private init; }

    /// <summary>
    /// The TeslaCam folder the clip sits in, read from its path.
    /// Firmware that wrote no event.json leaves no reason, so this is the only sign whether the clip was saved, kept by Sentry Mode, or is the rolling RecentClips buffer.
    /// </summary>
    public CamSourceFolder SourceFolder { get; private init; }

    /// <summary>The folder containing the recordings, excluding individual event timestamps.</summary>
    public string SourceDirectory { get; }

    public CamClip(string path, string name, DateTime timestamp, IEnumerable<CamChunk> chunks, CamEvent camEvent)
        : this(path, name, timestamp, chunks.ToList(), camEvent)
    {
    }

    // Keep the indexed list alive while either the rescanned clip or its open predecessor is in use.
    private CamClip(string path, string name, DateTime timestamp, IReadOnlyList<CamChunk> chunks, CamEvent camEvent)
    {
        FullPath = Path.GetFullPath(path);
        Name = name;
        Timestamp = timestamp;
        Chunks = chunks;
        Event = camEvent;
        ThumbnailPath = Path.Combine(FullPath, "thumb.png");
        EstimatedDuration = new ClipTimeline(Chunks).Duration;
        SourceDirectory = SourceDirectoryOf(FullPath);
        SourceFolder = SourceFolderNamed(Path.GetFileName(SourceDirectory));
    }

    /// <summary>
    /// Maps a clip folder, or returns null when the folder has no playable chunks.
    /// </summary>
    public static CamClip Map(string directory) =>
        Map(directory, CamChunk.Map(directory), hasEvent: File.Exists(Path.Combine(directory, "event.json")));

    internal static CamClip Map(string directory, IReadOnlyList<CamChunk> chunks, TimeSpan? duration = null, bool hasEvent = true)
    {
        if (chunks.Count == 0)
            return null;

        var eventData = hasEvent ? CamEvent.ReadFile(Path.Combine(directory, "event.json")) : null;
        var title = Path.GetFileName(directory);
        DateTime timestamp = default;

        var match = FolderNameRegex().Match(title);
        if (match.Success
            && DateTime.TryParseExact(match.Groups["date"].Value, "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var folderTimestamp))
        {
            timestamp = folderTimestamp;
            title = timestamp.ToString(CultureInfo.InvariantCulture);
        }
        else if (eventData?.Timestamp != default)
        {
            timestamp = eventData.Timestamp;
        }

        // Neither the folder name nor event.json supplied a timestamp (e.g. Tesla's RecentClips folder: loose files directly under it, with no date-named subfolder and no event metadata).
        // Fall back to the earliest chunk's timestamp, parsed from the file names, so the clip sorts and dates correctly instead of collapsing to DateTime.MinValue (1/1/0001).
        if (timestamp == default)
        {
            timestamp = chunks[0].Timestamp;
        }

        return new(directory, title, timestamp, chunks, eventData)
        {
            EstimatedDuration = duration ?? EstimateDuration(chunks, out _),
        };
    }

    /// <summary>
    /// Tesla almost always cuts a chunk short when recording stops, so counting it as a full minute made rows in the list read a minute or more longer than the player.
    /// That happens to the last chunk and to chunks around a gap in the recording, and a next chunk that doesn't start about a minute later is the only sign of a gap the file names give.
    /// Reading only those chunks' headers keeps the scan to a few reads per clip, since the other chunks are nearly always full minutes.
    /// The spacing alone can't stand in for a chunk's length: the car's clock can jump, so a full chunk can be followed by the next one a few seconds later.
    /// </summary>
    internal static TimeSpan EstimateDuration(IReadOnlyList<CamChunk> chunks, out bool reliable)
    {
        reliable = true;
        var nominalChunk = TimeSpan.FromSeconds(ClipTimeline.EstimatedChunkSeconds);
        var total = TimeSpan.Zero;

        for (var i = 0; i < chunks.Count; i++)
        {
            var ranFullMinute = i + 1 < chunks.Count
                && (chunks[i + 1].Timestamp - chunks[i].Timestamp - nominalChunk).Duration() <= RegularChunkSpacingTolerance;
            total += ranFullMinute ? nominalChunk : RecordedLengthOrNominal(chunks[i], nominalChunk, ref reliable);
        }

        return total;
    }

    /// <summary>
    /// Consecutive full chunks start 60 to 62 s apart on real drives, so a next chunk within a couple of seconds of a minute later means this one ran its full length.
    /// </summary>
    private static readonly TimeSpan RegularChunkSpacingTolerance = TimeSpan.FromSeconds(2);

    private static TimeSpan RecordedLengthOrNominal(CamChunk chunk, TimeSpan nominalChunk, ref bool reliable)
    {
        foreach (var camera in CameraNames.All)
        {
            if (!chunk.Files.TryGetValue(camera, out var file))
                continue;
            if (Mp4DurationReader.TryReadChunkDuration(file.FullPath) is { } recorded)
                return recorded < nominalChunk ? recorded : nominalChunk;

            // A locked file may be readable again on the next scan.
            reliable = false;
        }

        reliable = false;
        return nominalChunk;
    }

    /// <summary>
    /// Tesla keeps RecentClips chunks loose in the folder itself but puts each saved or Sentry event in its own subfolder, so the clip folder's name is checked before its parent's.
    /// </summary>
    private static string SourceDirectoryOf(string fullPath)
    {
        var folder = Path.TrimEndingDirectorySeparator(fullPath);
        var name = Path.GetFileName(folder);
        if (SourceFolderNamed(name) != CamSourceFolder.Other || Path.GetDirectoryName(folder) is not { } parent)
            return folder;

        // Backups can keep the timestamped events but rename the containing folder.
        return SourceFolderNamed(Path.GetFileName(parent)) != CamSourceFolder.Other || FolderNameRegex().IsMatch(name)
            ? parent
            : folder;
    }

    // Case-insensitive because copies made on other systems or by other tools don't always keep Tesla's capitalization.
    private static CamSourceFolder SourceFolderNamed(string name) => name?.ToUpperInvariant() switch
    {
        "RECENTCLIPS" => CamSourceFolder.RecentClips,
        "SAVEDCLIPS" => CamSourceFolder.SavedClips,
        "SENTRYCLIPS" => CamSourceFolder.SentryClips,
        _ => CamSourceFolder.Other,
    };

    /// <summary>
    /// Finds clip folders inside the specified root directory.
    /// </summary>
    public static IEnumerable<CamClip> FindClips(string rootDirectory) => FindClips(rootDirectory, null);

    internal static IEnumerable<CamClip> FindClips(string rootDirectory, ClipIndex index)
    {
        var pending = new Stack<string>();
        pending.Push(rootDirectory);

        while (pending.TryPop(out var directory))
        {
            var subfolders = new List<string>();
            var files = new List<Recording>();
            var hasEvent = false;
            CamClip clip;
            try
            {
                // Keep the directory handle closed across yields and reuse the same listing for both files and folders.
                foreach (var entry in new FileSystemEnumerable<Recording>(directory, static (ref FileSystemEntry item) =>
                    new Recording(item.ToSpecifiedFullPath(), item.IsDirectory, item.Length, item.LastWriteTimeUtc.Ticks, item.CreationTimeUtc.Ticks), SubfolderListingOptions)
                {
                    ShouldIncludePredicate = static (ref FileSystemEntry item) => item.IsDirectory
                        ? !IsHousekeepingFolder(item.FileName)
                        : item.FileName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
                            || item.FileName.Equals("event.json", StringComparison.OrdinalIgnoreCase),
                })
                {
                    if (entry.Folder)
                        subfolders.Add(entry.Path);
                    else if (entry.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        hasEvent = true;
                    else
                        files.Add(entry);
                }

                clip = index is null
                    ? Map(directory, ParseChunks(files), hasEvent: hasEvent)
                    : index.Map(directory, files, hasEvent);
            }
            catch (DirectoryNotFoundException) when (directory != rootDirectory)
            {
                // Deleted or moved since its parent was read, for example a clip removed in Explorer mid-scan.
                // The built-in recursion skipped these too, and the folders still to come are worth scanning.
                continue;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Skipping unreadable clip folder. Root={Root} Folder={Folder}", rootDirectory, directory);
                clip = null;
            }

            if (clip is not null)
                yield return clip;

            // Reversed so they come off the stack in the order the file system listed them.
            for (var i = subfolders.Count - 1; i >= 0; i--)
            {
                pending.Push(subfolders[i]);
            }
        }
    }

    // IgnoreInaccessible so one ACL-denied subfolder is skipped rather than aborting the entire scan.
    // It also keeps the scan out of the hidden "Application Data" style junctions Windows leaves in every profile: they deny listing, and some point back at their own parent folder.
    // AttributesToSkip defaults to Hidden | System, which silently dropped every clip under a SavedClips or SentryClips folder that a copy or repair tool had marked that way.
    private static readonly EnumerationOptions SubfolderListingOptions = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
    };

    internal readonly record struct Recording(string Path, bool Folder, long Length, long Modified, long Created);

    internal static IReadOnlyList<CamChunk> ParseChunks(List<Recording> files) =>
        CamChunk.Map(files.Select(entry => CamFile.TryMap(entry.Path)).OfType<CamFile>());

    public override string ToString() => $"{Name}";

    /// <summary>
    /// Windows keeps these folders at a drive root, and the Recycle Bin holds the clips the app's own Delete sent there, so scanning a drive root must not list them again as live clips.
    /// Skipping them by attribute used to do this by accident; matching the name keeps it working now that hidden and system folders are scanned.
    /// </summary>
    private static bool IsHousekeepingFolder(ReadOnlySpan<char> name)
        => name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)
        || name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"(?<date>\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2})")]
    private static partial Regex FolderNameRegex();
}
