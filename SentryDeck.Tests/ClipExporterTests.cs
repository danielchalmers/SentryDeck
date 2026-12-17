using System.IO;

namespace SentryDeck.Tests;

public sealed class ClipExporterTests
{
    private static readonly DateTime FirstTimestamp = new(2025, 1, 1, 12, 0, 0);

    // ExportAsync writes its scripts to a fixed folder shared with the real app, so the cleanup tests compare snapshots of it rather than asserting it is empty.
    private static readonly string ExportScriptDirectory =
        Path.Combine(Path.GetTempPath(), "SentryDeck", "exports");

    // A clip of three 60s chunks plus the matching opened media source.
    // Files never touch disk: ResolveEntries/BuildConcatScript work purely on the model. omitCameraFromChunk removes one camera's file from one chunk to exercise the truncation rules.
    private static (CamClip Clip, ClipMediaSource Source) CreateClip(
        string omitCamera = null,
        int omitFromChunkIndex = -1)
    {
        var chunks = new List<CamChunk>();

        for (var i = 0; i < 3; i++)
        {
            var timestamp = FirstTimestamp.AddMinutes(i);
            var files = CameraNames.All
                .Where(camera => !(camera == omitCamera && i == omitFromChunkIndex))
                .Select(camera => new CamFile($@"C:\clips\{timestamp:yyyy-MM-dd_HH-mm-ss}-{camera}.mp4", timestamp, camera));
            chunks.Add(new CamChunk(timestamp, files));
        }

        var clip = new CamClip(@"C:\clips", "Test Clip", FirstTimestamp, chunks, camEvent: null);

        var source = new ClipMediaSource(
            TimeSpan.FromSeconds(180),
            [TimeSpan.Zero, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120)],
            new Dictionary<string, string>(),
            [],
            chunks.Select(c => c.Timestamp).ToList(),
            Enumerable.Repeat(TimeSpan.FromSeconds(60), 3).ToList());

        return (clip, source);
    }

    private static ClipExportRequest Request(
        (CamClip Clip, ClipMediaSource Source) fixture,
        string camera,
        TimeSpan start,
        TimeSpan end,
        string outputPath = @"C:\out\export.mp4")
        => new(fixture.Clip, fixture.Source, camera, start, end, outputPath);

    // A path under the temp folder that nothing has created yet, so a test can prove the exporter deleted a file it wrote there.
    private static string TempOutputPath()
        => Path.Combine(Path.GetTempPath(), $"SentryDeckTests-{Guid.NewGuid():N}.mp4");

    // BuildArguments wraps the script path in the first pair of quotes it emits.
    private static string ScriptPathFromArguments(string arguments) => arguments.Split('"')[1];

    private static string[] ExportScriptFiles()
        => Directory.Exists(ExportScriptDirectory) ? Directory.GetFiles(ExportScriptDirectory) : [];

    [Fact]
    public void ResolveEntries_MapsSegmentsToTheCameraFiles()
    {
        var fixture = CreateClip();

        var entries = ClipExporter.ResolveEntries(
            Request(fixture, CameraNames.Front, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(90)));

        entries.Count.ShouldBe(2);
        entries[0].FilePath.ShouldEndWith("12-00-00-front.mp4");
        entries[0].InPoint.ShouldBe(TimeSpan.FromSeconds(30));
        entries[0].OutPoint.ShouldBeNull();
        entries[1].FilePath.ShouldEndWith("12-01-00-front.mp4");
        entries[1].InPoint.ShouldBeNull();
        entries[1].OutPoint.ShouldBe(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void ResolveEntries_TruncatesAtTheFirstMissingCameraFile()
    {
        // The back camera is missing its middle chunk: an export spanning all three keeps only the first, mirroring how playback truncates that camera's playlist.
        var fixture = CreateClip(omitCamera: CameraNames.Back, omitFromChunkIndex: 1);

        var entries = ClipExporter.ResolveEntries(
            Request(fixture, CameraNames.Back, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(150)),
            isSideFileReadable: _ => true);

        var entry = entries.ShouldHaveSingleItem();
        entry.FilePath.ShouldEndWith("12-00-00-back.mp4");
    }

    [Fact]
    public void ResolveEntries_TruncatesAtTheFirstUnreadableSideCameraFile()
    {
        // The back camera's middle chunk is present but corrupt (no readable duration): playback truncates that camera's playlist there, so the export must stop there too instead of feeding the unreadable file to FFmpeg's concat demuxer.
        var fixture = CreateClip();

        var entries = ClipExporter.ResolveEntries(
            Request(fixture, CameraNames.Back, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(150)),
            isSideFileReadable: path => !path.EndsWith("12-01-00-back.mp4"));

        var entry = entries.ShouldHaveSingleItem();
        entry.FilePath.ShouldEndWith("12-00-00-back.mp4");
    }

    [Fact]
    public void ResolveEntries_DoesNotProbeTheFrontCamera()
    {
        // Front chunks were probe-verified when the media source was built, so the export must not second-guess them (a probe failing everything would otherwise truncate the cut to nothing).
        var fixture = CreateClip();

        var entries = ClipExporter.ResolveEntries(
            Request(fixture, CameraNames.Front, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(150)),
            isSideFileReadable: _ => false);

        entries.Count.ShouldBe(3);
    }

    [Fact]
    public void ResolveEntries_RearIsReference_RejectsUnreadableFront()
    {
        var fixture = CreateClip();
        var request = Request(fixture, CameraNames.Front, TimeSpan.Zero, TimeSpan.FromSeconds(30)) with
        {
            MediaSource = fixture.Source with { ReferenceCamera = CameraNames.Back },
        };

        Should.Throw<InvalidOperationException>(() => ClipExporter.ResolveEntries(request, _ => false))
            .Message.ShouldContain("front");
    }

    [Fact]
    public void ResolveEntries_NoFootageForCameraInRange_Throws()
    {
        var fixture = CreateClip(omitCamera: CameraNames.LeftRepeater, omitFromChunkIndex: 0);

        Should.Throw<InvalidOperationException>(() => ClipExporter.ResolveEntries(
                Request(fixture, CameraNames.LeftRepeater, TimeSpan.Zero, TimeSpan.FromSeconds(90)),
                isSideFileReadable: _ => true))
            .Message.ShouldContain("left repeater");
    }

    [Fact]
    public void ResolveEntries_EmptyRange_Throws()
    {
        var fixture = CreateClip();

        Should.Throw<InvalidOperationException>(() => ClipExporter.ResolveEntries(
                Request(fixture, CameraNames.Front, TimeSpan.FromSeconds(200), TimeSpan.FromSeconds(300))))
            .Message.ShouldContain("contains no footage");
    }

    [Fact]
    public void BuildConcatScript_EmitsDirectivesOnlyForSetPoints()
    {
        var script = ClipExporter.BuildConcatScript(
        [
            (@"C:\clips\a.mp4", TimeSpan.FromSeconds(12.5), null),
            (@"C:\clips\b.mp4", null, null),
            (@"C:\clips\c.mp4", null, TimeSpan.FromSeconds(3.25)),
        ]);

        var lines = script.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        lines.ShouldBe(
        [
            "ffconcat version 1.0",
            "file 'C:/clips/a.mp4'",
            "inpoint 12.500000",
            "file 'C:/clips/b.mp4'",
            "file 'C:/clips/c.mp4'",
            "outpoint 3.250000",
        ]);
    }

    [Fact]
    public void BuildArguments_StreamCopiesTheConcatScript()
    {
        var arguments = ClipExporter.BuildArguments(@"C:\tmp\job.ffconcat", @"C:\out\clip.mp4");

        arguments.ShouldContain("-f concat");
        arguments.ShouldContain("-c copy");
        arguments.ShouldContain("\"C:\\tmp\\job.ffconcat\"");
        arguments.ShouldContain("\"C:\\out\\clip.mp4\"");
    }

    [Fact]
    public async Task ExportAsync_FfmpegNotInstalled_ThrowsWithInstallMessage()
    {
        // FFmpeg is downloaded in the background at startup, so an export attempted before it lands must tell the user to restart instead of surfacing a raw file-not-found.
        // Nothing may be written to disk before that check either.
        var fixture = CreateClip();
        var scriptsBefore = ExportScriptFiles();
        var exporter = new ClipExporter(() => null, (_, _, _) => Task.CompletedTask);

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => exporter.ExportAsync(
            Request(fixture, CameraNames.Front, TimeSpan.Zero, TimeSpan.FromSeconds(60))));

        exception.Message.ShouldContain("FFmpeg");
        ExportScriptFiles().ShouldBe(scriptsBefore, ignoreOrder: true);
    }

    [Fact]
    public async Task ExportAsync_WhenFfmpegFails_DeletesPartialOutputAndScript()
    {
        // FFmpeg had already begun writing when it failed, so without cleanup the user is left with a truncated file at the path they chose that looks like a finished export.
        var fixture = CreateClip();
        using var output = new TempFile();
        var outputPath = output.Path;
        string scriptPath = null;

        var exporter = new ClipExporter(
            () => @"C:\ffmpeg",
            (_, arguments, _) =>
            {
                scriptPath = ScriptPathFromArguments(arguments);
                File.WriteAllText(outputPath, "half-written");
                throw new InvalidOperationException("FFmpeg exited with code 1.");
            });

        await Should.ThrowAsync<InvalidOperationException>(() => exporter.ExportAsync(
            Request(fixture, CameraNames.Front, TimeSpan.Zero, TimeSpan.FromSeconds(60), outputPath)));

        scriptPath.ShouldNotBeNull();
        File.Exists(outputPath).ShouldBeFalse();
        File.Exists(scriptPath).ShouldBeFalse();
    }

    [Fact]
    public async Task ExportAsync_Canceled_DeletesPartialOutputAndScript()
    {
        // Closing the app cancels a running export, and nothing the export wrote may outlive it.
        var fixture = CreateClip();
        using var output = new TempFile();
        var outputPath = output.Path;
        string scriptPath = null;
        using var cancellation = new CancellationTokenSource();

        var exporter = new ClipExporter(
            () => @"C:\ffmpeg",
            async (_, arguments, cancellationToken) =>
            {
                scriptPath = ScriptPathFromArguments(arguments);
                await File.WriteAllTextAsync(outputPath, "half-written", CancellationToken.None);
                cancellation.Cancel();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            });

        await Should.ThrowAsync<OperationCanceledException>(() => exporter.ExportAsync(
            Request(fixture, CameraNames.Front, TimeSpan.Zero, TimeSpan.FromSeconds(60), outputPath),
            cancellation.Token));

        File.Exists(outputPath).ShouldBeFalse();
        File.Exists(scriptPath).ShouldBeFalse();
    }

    [Fact]
    public async Task RunFfmpegAsync_Canceled_StopsTheProcessSoItsFilesCanBeDeleted()
    {
        // Closing the app cancels a running export, and the cleanup right after must be able to delete the files the process was writing.
        // cmd.exe spinning in a built-in loop stands in for FFmpeg: it holds its redirected output open without starting a child process.
        using var held = new TempFile(extension: ".txt");
        using var cancellation = new CancellationTokenSource();
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

        var run = ClipExporter.RunFfmpegAsync(cmd, $"/d /c \"(for /l %i in (0,0,1) do @type nul) > \"{held.Path}\"\"", cancellation.Token);
        await Wait.UntilAsync(() => File.Exists(held.Path));
        cancellation.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(run);

        // A virus scanner may open the file for a moment once its writer exits, so the delete is retried; a process that kept running would hold the file until the wait gives up.
        await Wait.UntilAsync(() => TryDelete(held.Path));
    }

    [Fact]
    public async Task ExportAsync_PartialOutputBrieflyHeldOpen_StillDeletesIt()
    {
        // Antivirus opens a file the moment FFmpeg closes it, so the first delete can fail even though the file is free a moment later.
        var fixture = CreateClip();
        using var output = new TempFile();
        var outputPath = output.Path;
        FileStream scanner = null;

        var exporter = new ClipExporter(
            () => @"C:\ffmpeg",
            (_, _, _) =>
            {
                File.WriteAllText(outputPath, "half-written");
                scanner = new FileStream(outputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                _ = Task.Delay(100).ContinueWith(_ => scanner.Dispose(), TaskScheduler.Default);
                throw new InvalidOperationException("FFmpeg exited with code 1.");
            });

        await Should.ThrowAsync<InvalidOperationException>(() => exporter.ExportAsync(
            Request(fixture, CameraNames.Front, TimeSpan.Zero, TimeSpan.FromSeconds(60), outputPath)));

        File.Exists(outputPath).ShouldBeFalse();
    }

    // True once the file is deleted (or already gone); false while another process still holds it open.
    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
