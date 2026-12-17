using System.Diagnostics;
using System.IO;
using SentryDeck;
using SentryDeck.Tests;

var root = Directory.CreateTempSubdirectory("SentryDeck-bench-");
try
{
    // Keep generated playlists inside the fixture so repeated runs leave no files behind.
    Environment.SetEnvironmentVariable("TMP", root.FullName);
    var bytes = TestMp4.Build(version: 0, timescale: 1000, duration: 59967);
    for (var i = 0; i < 300; i++)
    {
        var date = new DateTime(2025, 10, 1).AddHours(i);
        var folder = root.CreateSubdirectory(date.ToString("yyyy-MM-dd_HH-mm-ss"));
        File.WriteAllText(Path.Combine(folder.FullName, "event.json"), """{"city":"Austin"}""");
        for (var j = 0; j < 6; j++)
        {
            foreach (var camera in CameraNames.All)
                File.WriteAllBytes(Path.Combine(folder.FullName, $"{date.AddMinutes(j):yyyy-MM-dd_HH-mm-ss}-{camera}.mp4"), bytes);
        }
    }

    var clips = CamStorage.Map(root.FullName).Clips;
    if (clips.Count != 300 || clips.Any(c => c.Chunks.Count != 6))
        throw new InvalidOperationException();

    Measure("Scan 10,800 files", () => CamStorage.Map(root.FullName));
    Measure("First scan in a new window", () =>
    {
        if (new ClipIndex().Scan(root.FullName).Count != clips.Count)
            throw new InvalidOperationException();
    });
    var index = new ClipIndex();
    var loaded = index.Scan(root.FullName);
    Measure("Refresh unchanged library", () => loaded = index.Scan(root.FullName));
    if (loaded.Count != clips.Count || loaded.Any(clip => clip.EstimatedDuration != clips[0].EstimatedDuration))
        throw new InvalidOperationException();
    var builder = new FfconcatMediaSourceBuilder();
    Measure("Prepare 10 six-camera clips", () =>
    {
        foreach (var clip in clips.Take(10))
            builder.Build(clip);
    });

    var singles = clips.Take(10).Select(clip =>
        new CamClip(clip.FullPath, clip.Name, clip.Timestamp, clip.Chunks.Take(1), clip.Event)).ToList();
    foreach (var direct in new[] { false, true })
    {
        var singleBuilder = new FfconcatMediaSourceBuilder { OpenSingleFilesDirectly = direct };
        Measure($"Prepare 10 single-chunk clips, direct={direct}", () =>
        {
            foreach (var clip in singles)
                singleBuilder.Build(clip);
        });
    }

    var rows = Enumerable.Range(0, 5000).Select(i =>
        new CamClip(Path.Combine(root.FullName, i.ToString()), $"Clip {i}", clips[i % clips.Count].Timestamp, [], clips[0].Event)).ToList();
    var library = new MainWindowViewModel(() => null, _ => rows).Library;
    library.LoadClipsAsync([root.FullName]).GetAwaiter().GetResult();
    var alternate = false;
    Measure("Search 5,000 rows + count", () =>
    {
        alternate = !alternate;
        library.FilterText = alternate ? "Austin 11" : "Austin 12";
        var count = library.ClipCount;
        if (library.FilteredClips.Count != count || count == 0)
            throw new InvalidOperationException();
    });
}
finally
{
    root.Delete(true);
}

static void Measure(string name, Action run)
{
    run();
    run();
    var samples = new List<double>();
    var allocations = new List<long>();
    for (var i = 0; i < 15; i++)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        run();
        samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        allocations.Add(GC.GetAllocatedBytesForCurrentThread() - before);
    }
    samples.Sort();
    allocations.Sort();
    Console.WriteLine($"{name}: median {samples[7]:F2} ms, max {samples[^1]:F2} ms, {allocations[7]:N0} B allocated");
}
