using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Serilog;

namespace SentryDeck;

/// <summary>
/// Reuses unchanged camera groups during refresh and keeps only hashed identities and estimated durations between runs.
/// Each scan still walks the drive, reads event details afresh and creates new clip and thumbnail identities.
/// </summary>
public sealed class ClipIndex(string path)
{
    private const int Capacity = 8192;
    private readonly Dictionary<string, WeakReference<IReadOnlyList<CamChunk>>> _groups = [];
    private Dictionary<string, long> _durations;
    private Queue<string> _insertionOrder;
    private bool _dirty;

    public IReadOnlyList<CamClip> Scan(string root)
    {
        if (_durations is null)
        {
            _durations = Read();
            _insertionOrder = new(_durations.Keys);
        }
        if (_groups.Count >= Capacity)
        {
            foreach (var key in _groups.Where(pair => !pair.Value.TryGetTarget(out _)).Select(pair => pair.Key).ToArray())
                _groups.Remove(key);
        }

        var clips = CamClip.FindClips(Path.GetFullPath(root), this).ToList();
        if (_dirty)
            Save();
        return clips;
    }

    internal CamClip Map(string directory, List<CamClip.Recording> files, bool hasEvent)
    {
        if (files.Count == 0)
            return null;

        var key = Fingerprint(files);
        if (!_groups.TryGetValue(key, out var previous) || !previous.TryGetTarget(out var chunks))
            chunks = CamClip.ParseChunks(files);

        if (chunks.Count == 0)
            return null;

        // Duplicate resolution depends on which files can actually be opened today.
        if (chunks.Sum(chunk => chunk.Files.Count) != files.Count)
            return CamClip.Map(directory, chunks, hasEvent: hasEvent);

        if (!_durations.TryGetValue(key, out var ticks) || ticks <= 0 || ticks > TimeSpan.FromMinutes(chunks.Count).Ticks)
        {
            ticks = CamClip.EstimateDuration(chunks, out var reliable).Ticks;
            if (reliable)
            {
                if (!_durations.ContainsKey(key))
                {
                    if (_durations.Count >= Capacity)
                        _durations.Remove(_insertionOrder.Dequeue());
                    _insertionOrder.Enqueue(key);
                }

                _durations[key] = ticks;
                _dirty = true;
            }
        }

        var clip = CamClip.Map(directory, chunks, TimeSpan.FromTicks(ticks), hasEvent);
        if (_groups.Count < Capacity || previous is not null)
            _groups[key] = new(clip.Chunks);
        return clip;
    }

    private static string Fingerprint(List<CamClip.Recording> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<long> fields = stackalloc long[4];
        foreach (var file in files)
        {
            fields[0] = file.Path.Length;
            fields[1] = file.Length;
            fields[2] = file.Modified;
            fields[3] = file.Created;
            hash.AppendData(MemoryMarshal.AsBytes(fields));
            hash.AppendData(MemoryMarshal.AsBytes(file.Path.AsSpan()));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private Dictionary<string, long> Read()
    {
        try
        {
            if (File.Exists(path))
            {
                using var stream = File.OpenRead(path);
                if (stream.Length <= Capacity * 100 && JsonSerializer.Deserialize<Dictionary<string, long>>(stream) is { Count: <= Capacity } entries)
                    return entries;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Debug(ex, "Ignoring unreadable duration cache");
        }

        return [];
    }

    private void Save()
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            try
            {
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(_durations));
                File.Move(temporary, path, overwrite: true);
                _dirty = false;
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "Could not save duration cache");
        }
    }
}
