using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace SentryDeck;

/// <summary>
/// Reuses unchanged camera groups and duration estimates for the lifetime of the window.
/// Each scan still walks the drive, reads event details afresh and creates new clip and thumbnail identities.
/// </summary>
public sealed class ClipIndex
{
    private const int Capacity = 8192;
    private readonly Dictionary<string, Entry> _entries = [];
    private readonly Queue<string> _insertionOrder = [];

    private sealed record Entry(WeakReference<IReadOnlyList<CamChunk>> Chunks, TimeSpan Duration);

    public IReadOnlyList<CamClip> Scan(string root) =>
        CamClip.FindClips(Path.GetFullPath(root), this).ToList();

    internal CamClip Map(string directory, List<CamClip.Recording> files, bool hasEvent)
    {
        if (files.Count == 0)
            return null;

        var key = Fingerprint(files);
        _entries.TryGetValue(key, out var cached);
        if (cached is null || !cached.Chunks.TryGetTarget(out var chunks))
            chunks = CamClip.ParseChunks(files);

        if (chunks.Count == 0)
            return null;

        // Duplicate resolution depends on which files can actually be opened today.
        if (chunks.Sum(chunk => chunk.Files.Count) != files.Count)
            return CamClip.Map(directory, chunks, hasEvent: hasEvent);

        var reliable = true;
        var duration = cached?.Duration ?? CamClip.EstimateDuration(chunks, out reliable);
        var clip = CamClip.Map(directory, chunks, duration, hasEvent);
        if (!reliable)
            return clip;

        if (cached is null)
        {
            if (_entries.Count >= Capacity)
                _entries.Remove(_insertionOrder.Dequeue());
            _insertionOrder.Enqueue(key);
        }

        _entries[key] = new(new(clip.Chunks), duration);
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
}
