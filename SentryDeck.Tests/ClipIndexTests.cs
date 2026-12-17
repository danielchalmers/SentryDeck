using System.IO;

namespace SentryDeck.Tests;

public sealed class ClipIndexTests
{
    [Fact]
    public void Scan_UnchangedRecordings_ReusesGroupsButRefreshesEvents()
    {
        using var files = TestClipFiles.Create(1);
        var path = Path.Combine(files.RootPath, "index.json");
        var index = new ClipIndex(path);
        var first = index.Scan(files.RootPath).Single();

        File.WriteAllText(Path.Combine(files.RootPath, "event.json"), """{"city":"Austin"}""");
        var second = index.Scan(files.RootPath).Single();

        second.Chunks[0].ShouldBeSameAs(first.Chunks[0]);
        second.Event.City.ShouldBe("Austin");
        second.ThumbnailPath.ShouldNotBeSameAs(first.ThumbnailPath);
        File.ReadAllText(path).ShouldNotContain("Austin");
        File.ReadAllText(path).ShouldNotContain("front");
        File.ReadAllText(path).ShouldNotContain(Path.GetFileName(files.RootPath));
    }

    [Fact]
    public void Scan_ChangedAndRemovedFiles_UpdatesAfterRestart()
    {
        using var files = TestClipFiles.Create(1, cameras: [CameraNames.Front]);
        var path = Path.Combine(files.RootPath, "index.json");
        new ClipIndex(path).Scan(files.RootPath).Single().EstimatedDuration.ShouldBe(TimeSpan.FromMinutes(1));
        var video = files.GetPath(0, CameraNames.Front);
        File.WriteAllBytes(video, TestMp4.BuildWithDuration(TimeSpan.FromSeconds(7)));
        File.SetLastWriteTimeUtc(video, DateTime.UtcNow.AddMinutes(-5));

        var restarted = new ClipIndex(path);
        restarted.Scan(files.RootPath).Single().EstimatedDuration.ShouldBe(TimeSpan.FromSeconds(7));
        File.Delete(video);
        restarted.Scan(files.RootPath).ShouldBeEmpty();
    }

    [Fact]
    public void Scan_LockedFile_RetriesHeaderWhenReleased()
    {
        using var files = TestClipFiles.Create(1, cameras: [CameraNames.Front], chunkDurations: [TimeSpan.FromSeconds(7)]);
        var index = new ClipIndex(Path.Combine(files.RootPath, "index.json"));
        using (File.Open(files.GetPath(0, CameraNames.Front), FileMode.Open, FileAccess.Read, FileShare.None))
            index.Scan(files.RootPath).Single().EstimatedDuration.ShouldBe(TimeSpan.FromMinutes(1));

        index.Scan(files.RootPath).Single().EstimatedDuration.ShouldBe(TimeSpan.FromSeconds(7));
    }

    [Fact]
    public void Scan_CorruptOrUnwritableCache_StillDiscoversClips()
    {
        using var files = TestClipFiles.Create(1);
        var path = Path.Combine(files.RootPath, "index.json");
        File.WriteAllText(path, "{");
        new ClipIndex(path).Scan(files.RootPath).Count.ShouldBe(1);
        new ClipIndex(files.RootPath).Scan(files.RootPath).Count.ShouldBe(1);
    }
}
