using System.IO;

namespace SentryDeck.Tests;

public sealed class ClipIndexTests
{
    [Fact]
    public void Scan_UnchangedRecordings_ReusesGroupsButRefreshesEvents()
    {
        using var files = TestClipFiles.Create(1);
        var index = new ClipIndex();
        var first = index.Scan(files.RootPath).Single();

        File.WriteAllText(Path.Combine(files.RootPath, "event.json"), """{"city":"Austin"}""");
        var second = index.Scan(files.RootPath).Single();

        second.Chunks[0].ShouldBeSameAs(first.Chunks[0]);
        second.Event.City.ShouldBe("Austin");
        second.ThumbnailPath.ShouldNotBeSameAs(first.ThumbnailPath);
    }

    [Fact]
    public void Scan_ChangedAndRemovedFiles_UpdatesWithinSession()
    {
        using var files = TestClipFiles.Create(1, cameras: [CameraNames.Front]);
        var index = new ClipIndex();
        index.Scan(files.RootPath).Single().EstimatedDuration.ShouldBe(TimeSpan.FromMinutes(1));
        var video = files.GetPath(0, CameraNames.Front);
        File.WriteAllBytes(video, TestMp4.BuildWithDuration(TimeSpan.FromSeconds(7)));
        File.SetLastWriteTimeUtc(video, DateTime.UtcNow.AddMinutes(-5));

        index.Scan(files.RootPath).Single().EstimatedDuration.ShouldBe(TimeSpan.FromSeconds(7));
        File.Delete(video);
        index.Scan(files.RootPath).ShouldBeEmpty();
    }

    [Fact]
    public void Scan_LockedFile_RetriesHeaderWhenReleased()
    {
        using var files = TestClipFiles.Create(1, cameras: [CameraNames.Front], chunkDurations: [TimeSpan.FromSeconds(7)]);
        var index = new ClipIndex();
        using (File.Open(files.GetPath(0, CameraNames.Front), FileMode.Open, FileAccess.Read, FileShare.None))
            index.Scan(files.RootPath).Single().EstimatedDuration.ShouldBe(TimeSpan.FromMinutes(1));

        index.Scan(files.RootPath).Single().EstimatedDuration.ShouldBe(TimeSpan.FromSeconds(7));
    }

    [Fact]
    public void Scan_NewWindow_DoesNotReusePreviousDurationOrWriteFiles()
    {
        using var files = TestClipFiles.Create(1, cameras: [CameraNames.Front], chunkDurations: [TimeSpan.FromSeconds(7)]);
        var index = new ClipIndex();
        index.Scan(files.RootPath).Single().EstimatedDuration.ShouldBe(TimeSpan.FromSeconds(7));

        // An exclusive lock makes a new probe fall back to the nominal minute.
        using var held = File.Open(files.GetPath(0, CameraNames.Front), FileMode.Open, FileAccess.Read, FileShare.None);
        index.Scan(files.RootPath).Single().EstimatedDuration.ShouldBe(TimeSpan.FromSeconds(7));
        new ClipIndex().Scan(files.RootPath).Single().EstimatedDuration.ShouldBe(TimeSpan.FromMinutes(1));
        Directory.GetFiles(files.RootPath).ShouldHaveSingleItem();
    }
}
