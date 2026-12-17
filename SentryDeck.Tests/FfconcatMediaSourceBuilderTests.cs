using System.Globalization;
using System.IO;

namespace SentryDeck.Tests;

public sealed class FfconcatMediaSourceBuilderTests : IDisposable
{
    private readonly TestPlaylistDirectory _playlists = new();

    [Fact]
    public void Build_OneIncludedRecording_OpensItDirectlyWithoutCreatingPlaylists()
    {
        using var files = TestClipFiles.Create(2);
        var builder = new FfconcatMediaSourceBuilder { PlaylistDirectory = _playlists.Path, OpenSingleFilesDirectly = true };
        var source = builder.Build(files.Clip, new HashSet<int> { 0 });

        foreach (var camera in CameraNames.All)
            source.CameraPlaylistPaths[camera].ShouldBe(files.GetPath(1, camera));
        source.Duration.ShouldBe(TimeSpan.FromMinutes(1));
        Directory.Exists(_playlists.Path).ShouldBeFalse();
    }

    [Fact]
    public void Build_ShortSideCamera_OpensItDirectlyAndKeepsFrontPlaylist()
    {
        using var files = TestClipFiles.Create(2);
        File.Delete(files.GetPath(1, CameraNames.Back));
        var builder = new FfconcatMediaSourceBuilder { PlaylistDirectory = _playlists.Path, OpenSingleFilesDirectly = true };
        var source = builder.Build(files.Clip);

        source.CameraPlaylistPaths[CameraNames.Back].ShouldBe(files.GetPath(0, CameraNames.Back));
        source.DurationOf(CameraNames.Back).ShouldBe(TimeSpan.FromMinutes(1));
        source.CameraPlaylistPaths[CameraNames.Front].ShouldEndWith(".ffconcat");
        source.DurationOf(CameraNames.Front).ShouldBe(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void Build_CanceledSelection_DoesNotWritePlaylists()
    {
        using var files = TestClipFiles.Create(chunkCount: 1);
        var builder = _playlists.CreateBuilder();
        Should.Throw<OperationCanceledException>(() => builder.Build(files.Clip, null, new CancellationToken(true)));
        Directory.Exists(_playlists.Path).ShouldBeFalse();
    }

    [Fact]
    public void Build_WritesPlaylistWithProbedDurations()
    {
        // Test fixtures write minimal valid mp4 files whose moov encodes a 60s duration.
        using var clipFiles = TestClipFiles.Create(chunkCount: 2);

        var mediaSource = Build(clipFiles.Clip);

        mediaSource.Duration.ShouldBe(TimeSpan.FromSeconds(120));
        mediaSource.ChunkStarts.ShouldBe([TimeSpan.Zero, TimeSpan.FromSeconds(60)]);
        mediaSource.CameraPlaylistPaths.Keys.ShouldBe(CameraNames.All, ignoreOrder: true);

        var frontPlaylistPath = mediaSource.CameraPlaylistPaths[CameraNames.Front];
        File.Exists(frontPlaylistPath).ShouldBeTrue();
        Path.GetExtension(frontPlaylistPath).ShouldBe(".ffconcat");

        var frontFile0 = clipFiles.GetFfconcatPath(0, CameraNames.Front);
        var frontFile1 = clipFiles.GetFfconcatPath(1, CameraNames.Front);
        var expected =
            "ffconcat version 1.0" + Environment.NewLine +
            $"file '{frontFile0}'" + Environment.NewLine +
            $"duration {(60.0).ToString("F6", CultureInfo.InvariantCulture)}" + Environment.NewLine +
            "outpoint 60.000000" + Environment.NewLine +
            $"file '{frontFile1}'" + Environment.NewLine +
            $"duration {(60.0).ToString("F6", CultureInfo.InvariantCulture)}" + Environment.NewLine;

        File.ReadAllText(frontPlaylistPath).ShouldBe(expected);
    }

    [Fact]
    public void Build_Hw3FourCameraClip_BuildsExactlyThoseFourAndNoPillars()
    {
        // An HW3 clip has no pillar files; their absence is normal, not corruption.
        string[] hw3 = [CameraNames.Front, CameraNames.Back, CameraNames.LeftRepeater, CameraNames.RightRepeater];
        using var clipFiles = TestClipFiles.Create(chunkCount: 2, cameras: hw3);

        var mediaSource = Build(clipFiles.Clip);

        mediaSource.CameraPlaylistPaths.Keys.ShouldBe(hw3, ignoreOrder: true);
    }

    [Fact]
    public void Build_UnknownCameraSuffix_StillGetsAPlaylist()
    {
        // A future/unrecognized camera must be surfaced, not silently dropped.
        string[] cameras = [CameraNames.Front, "front_bumper"];
        using var clipFiles = TestClipFiles.Create(chunkCount: 1, cameras: cameras);

        var mediaSource = Build(clipFiles.Clip);

        mediaSource.CameraPlaylistPaths.Keys.ShouldContain("front_bumper");
        File.ReadAllText(mediaSource.CameraPlaylistPaths["front_bumper"])
            .ShouldContain(clipFiles.GetFfconcatPath(0, "front_bumper"));
    }

    [Fact]
    public void Build_CameraMissingFromLaterChunk_TruncatesThatCamerasPlaylist()
    {
        using var clipFiles = TestClipFiles.Create(chunkCount: 3);
        File.Delete(clipFiles.GetPath(1, CameraNames.LeftRepeater));
        var chunkWithoutLeft = new CamChunk(
            clipFiles.Clip.Chunks[1].Timestamp,
            clipFiles.Clip.Chunks[1].Files.Values.Where(f => f.Camera != CameraNames.LeftRepeater));
        var chunks = clipFiles.Clip.Chunks.ToList();
        chunks[1] = chunkWithoutLeft;
        var clip = new CamClip(clipFiles.Clip.FullPath, clipFiles.Clip.Name, clipFiles.Clip.Timestamp, chunks, camEvent: null);

        var mediaSource = Build(clip);

        mediaSource.CameraPlaylistPaths.ContainsKey(CameraNames.LeftRepeater).ShouldBeTrue();

        var leftPlaylistPath = mediaSource.CameraPlaylistPaths[CameraNames.LeftRepeater];
        var leftContent = File.ReadAllText(leftPlaylistPath);

        // Only chunk 0's file should appear; chunk 1 is missing so the camera's playlist stops there, and chunk 2 (which does have the file) must not be included since it comes after the gap.
        leftContent.ShouldContain(clipFiles.GetFfconcatPath(0, CameraNames.LeftRepeater));
        leftContent.ShouldNotContain(clipFiles.GetFfconcatPath(2, CameraNames.LeftRepeater));

        // Front is present in every chunk, so it still covers the full clip.
        var frontContent = File.ReadAllText(mediaSource.CameraPlaylistPaths[CameraNames.Front]);
        frontContent.ShouldContain(clipFiles.GetFfconcatPath(0, CameraNames.Front));
        frontContent.ShouldContain(clipFiles.GetFfconcatPath(1, CameraNames.Front));
        frontContent.ShouldContain(clipFiles.GetFfconcatPath(2, CameraNames.Front));
    }

    [Fact]
    public void Build_CameraMissingFromChunkZero_OmitsCameraEntirely()
    {
        using var clipFiles = TestClipFiles.Create(chunkCount: 2, omitCamerasFromChunkZero: new HashSet<string> { CameraNames.Back });

        var mediaSource = Build(clipFiles.Clip);

        mediaSource.CameraPlaylistPaths.ContainsKey(CameraNames.Back).ShouldBeFalse();
    }

    [Fact]
    public void Build_SideCameraUnreadableInFirstChunk_OmitsCameraEntirely()
    {
        // A camera whose first file is corrupt has nothing to sit at the timeline's origin, so it is dropped exactly like one missing from chunk zero.
        // Registering it with an entry-less playlist would advertise a camera that fails at play time instead of reporting no footage.
        using var clipFiles = TestClipFiles.Create(chunkCount: 2);
        File.WriteAllBytes(clipFiles.GetPath(0, CameraNames.Back), TestMp4.GarbageBytes);

        var mediaSource = Build(clipFiles.Clip);

        mediaSource.CameraPlaylistPaths.ContainsKey(CameraNames.Back).ShouldBeFalse();
        mediaSource.CameraPlaylistPaths.ContainsKey(CameraNames.Front).ShouldBeTrue();

        // The shared timeline is front-driven, so the back camera's loss leaves it untouched.
        mediaSource.ChunkStarts.Count.ShouldBe(2);
        mediaSource.Duration.ShouldBe(TimeSpan.FromSeconds(120));
        mediaSource.AutoExcludedChunkIndices.ShouldBeEmpty();
    }

    [Fact]
    public void Build_EscapesSingleQuoteInPath()
    {
        using var temp = new TempDirectory(suffix: "-with'quote");

        var timestamp = new DateTime(2023, 2, 23, 14, 14, 48);
        var frontPath = temp.Write($"{timestamp:yyyy-MM-dd_HH-mm-ss}-front.mp4", TestMp4.BuildWithDuration(TimeSpan.FromSeconds(60)));
        var frontFile = new CamFile(frontPath, timestamp, CameraNames.Front);
        var chunk = new CamChunk(timestamp, [frontFile]);
        var clip = new CamClip(temp.Path, "Test Clip", timestamp, [chunk], camEvent: null);

        var mediaSource = Build(clip);

        var content = File.ReadAllText(mediaSource.CameraPlaylistPaths[CameraNames.Front]);
        var expectedEscapedPath = frontFile.FullPath.Replace('\\', '/').Replace("'", "'\\''");

        content.ShouldContain($"file '{expectedEscapedPath}'");
    }

    [Fact]
    public void Build_OverwritesPlaylistOnRebuild()
    {
        using var clipFiles = TestClipFiles.Create(chunkCount: 1);

        var first = Build(clipFiles.Clip);
        var firstContent = File.ReadAllText(first.CameraPlaylistPaths[CameraNames.Front]);

        var second = Build(clipFiles.Clip);
        var secondContent = File.ReadAllText(second.CameraPlaylistPaths[CameraNames.Front]);

        first.CameraPlaylistPaths[CameraNames.Front].ShouldBe(second.CameraPlaylistPaths[CameraNames.Front]);
        secondContent.ShouldBe(firstContent);
    }

    [Fact]
    public void Build_ClipFolderRenamedToAVeryLongName_StillWritesEveryCamerasPlaylist()
    {
        // A folder renamed without a date keeps its whole name as the clip name, and one of a couple of hundred characters used to push the playlist file names past the 255-character limit, so the clip failed to open.
        using var clipFiles = TestClipFiles.Create(chunkCount: 1);
        var longName = string.Concat(Enumerable.Repeat("Road trip along the coast ", 10));
        var clip = new CamClip(clipFiles.Clip.FullPath, longName, clipFiles.Clip.Timestamp, clipFiles.Clip.Chunks, camEvent: null);

        var mediaSource = Build(clip);

        mediaSource.CameraPlaylistPaths.Keys.ShouldBe(CameraNames.All, ignoreOrder: true);
        foreach (var (camera, playlistPath) in mediaSource.CameraPlaylistPaths)
        {
            File.ReadAllText(playlistPath).ShouldContain(clipFiles.GetFfconcatPath(0, camera));
        }
    }

    [Fact]
    public void Build_TwoDifferentClipsWithTheSameName_WritePlaylistsToDifferentPaths()
    {
        // Clips are named from their folder timestamp, so a RecentClips/SavedClips pair -- or the same footage on two drives -- genuinely share a name.
        // If the name alone keyed the playlist file, one clip would silently play the other's footage: wrong video, no exception.
        using var firstFiles = TestClipFiles.Create(chunkCount: 1);
        using var secondFiles = TestClipFiles.Create(chunkCount: 1);
        firstFiles.Clip.Name.ShouldBe(secondFiles.Clip.Name);

        var first = Build(firstFiles.Clip);
        var second = Build(secondFiles.Clip);

        var firstPlaylist = first.CameraPlaylistPaths[CameraNames.Front];
        var secondPlaylist = second.CameraPlaylistPaths[CameraNames.Front];
        firstPlaylist.ShouldNotBe(secondPlaylist);

        var firstRoot = firstFiles.RootPath.Replace('\\', '/');
        var secondRoot = secondFiles.RootPath.Replace('\\', '/');

        var firstContent = File.ReadAllText(firstPlaylist);
        firstContent.ShouldContain(firstRoot);
        firstContent.ShouldNotContain(secondRoot);

        var secondContent = File.ReadAllText(secondPlaylist);
        secondContent.ShouldContain(secondRoot);
        secondContent.ShouldNotContain(firstRoot);
    }

    [Fact]
    public void Build_ExcludingMiddleChunk_RemovesItFromEveryCamerasPlaylistAndShrinksTimeline()
    {
        using var clipFiles = TestClipFiles.Create(chunkCount: 3);

        var mediaSource = Build(clipFiles.Clip, new HashSet<int> { 1 });

        // Two remaining chunks (0 and 2), each probing as 60s.
        mediaSource.Duration.ShouldBe(TimeSpan.FromSeconds(120));
        mediaSource.ChunkStarts.ShouldBe([TimeSpan.Zero, TimeSpan.FromSeconds(60)]);

        // The dropped minute is still missing from the wall clock, so the timeline must mark it.
        mediaSource.GapPositions.ShouldBe([TimeSpan.FromSeconds(60)]);

        foreach (var camera in CameraNames.All)
        {
            var content = File.ReadAllText(mediaSource.CameraPlaylistPaths[camera]);
            content.ShouldContain(clipFiles.GetFfconcatPath(0, camera));
            content.ShouldNotContain(clipFiles.GetFfconcatPath(1, camera));
            content.ShouldContain(clipFiles.GetFfconcatPath(2, camera));
        }
    }

    [Fact]
    public void Build_ExcludingChunkZero_StartsTimelineAtNextChunk()
    {
        using var clipFiles = TestClipFiles.Create(chunkCount: 2);

        var mediaSource = Build(clipFiles.Clip, new HashSet<int> { 0 });

        mediaSource.Duration.ShouldBe(TimeSpan.FromSeconds(60));
        mediaSource.ChunkStarts.ShouldBe([TimeSpan.Zero]);

        var frontContent = File.ReadAllText(mediaSource.CameraPlaylistPaths[CameraNames.Front]);
        frontContent.ShouldNotContain(clipFiles.GetFfconcatPath(0, CameraNames.Front));
        frontContent.ShouldContain(clipFiles.GetFfconcatPath(1, CameraNames.Front));
    }

    [Fact]
    public void Build_AllChunksExcluded_ReturnsEmptySourceWithNoPlaylists()
    {
        using var clipFiles = TestClipFiles.Create(chunkCount: 3);

        var mediaSource = Build(clipFiles.Clip, new HashSet<int> { 0, 1, 2 });

        mediaSource.Duration.ShouldBe(TimeSpan.Zero);
        mediaSource.ChunkStarts.ShouldBeEmpty();
        mediaSource.CameraPlaylistPaths.ShouldBeEmpty();

        // Auto-exclusions report only what the builder dropped on its own; the caller already knows what it excluded, and folding the two together would double-count them downstream.
        mediaSource.AutoExcludedChunkIndices.ShouldBeEmpty();
        mediaSource.ToMediaTime(clipFiles.Clip.Chunks[0].Timestamp).ShouldBeNull();
    }

    [Fact]
    public void Build_ExclusionAndCameraGapTruncation_InteractOnRemainingSequence()
    {
        using var clipFiles = TestClipFiles.Create(chunkCount: 4);

        // Remove the left-repeater file from chunk 2 (a gap for that camera).
        File.Delete(clipFiles.GetPath(2, CameraNames.LeftRepeater));
        var chunkWithoutLeft = new CamChunk(
            clipFiles.Clip.Chunks[2].Timestamp,
            clipFiles.Clip.Chunks[2].Files.Values.Where(f => f.Camera != CameraNames.LeftRepeater));
        var chunks = clipFiles.Clip.Chunks.ToList();
        chunks[2] = chunkWithoutLeft;
        var clip = new CamClip(clipFiles.Clip.FullPath, clipFiles.Clip.Name, clipFiles.Clip.Timestamp, chunks, camEvent: null);

        // Exclude chunk 1 (corrupt).
        // Remaining sequence for left-repeater is [0, 2(gap), 3]; the gap at chunk 2 must still truncate the left-repeater playlist after chunk 0.
        var mediaSource = Build(clip, new HashSet<int> { 1 });

        mediaSource.ChunkStarts.Count.ShouldBe(3); // chunks 0, 2, 3 remain in the shared timeline.

        var leftContent = File.ReadAllText(mediaSource.CameraPlaylistPaths[CameraNames.LeftRepeater]);
        leftContent.ShouldContain(clipFiles.GetFfconcatPath(0, CameraNames.LeftRepeater));
        leftContent.ShouldNotContain(clipFiles.GetFfconcatPath(3, CameraNames.LeftRepeater));

        var frontContent = File.ReadAllText(mediaSource.CameraPlaylistPaths[CameraNames.Front]);
        frontContent.ShouldNotContain(clipFiles.GetFfconcatPath(1, CameraNames.Front));
        frontContent.ShouldContain(clipFiles.GetFfconcatPath(0, CameraNames.Front));
        frontContent.ShouldContain(clipFiles.GetFfconcatPath(2, CameraNames.Front));
        frontContent.ShouldContain(clipFiles.GetFfconcatPath(3, CameraNames.Front));
    }

    [Fact]
    public void Build_AllFilesUnprobeable_AutoExcludesChunkForAllCameras()
    {
        using var clipFiles = TestClipFiles.Create(chunkCount: 3);

        foreach (var camera in CameraNames.All)
            File.WriteAllBytes(clipFiles.GetPath(1, camera), TestMp4.GarbageBytes);

        var mediaSource = Build(clipFiles.Clip);

        mediaSource.AutoExcludedChunkIndices.ShouldBe([1]);
        mediaSource.Duration.ShouldBe(TimeSpan.FromSeconds(120));
        mediaSource.ChunkStarts.ShouldBe([TimeSpan.Zero, TimeSpan.FromSeconds(60)]);

        // The dropped minute leaves the same wall-clock hole as a chunk missing from disk.
        mediaSource.GapPositions.ShouldBe([TimeSpan.FromSeconds(60)]);

        foreach (var camera in CameraNames.All)
        {
            var content = File.ReadAllText(mediaSource.CameraPlaylistPaths[camera]);
            content.ShouldContain(clipFiles.GetFfconcatPath(0, camera));
            content.ShouldNotContain(clipFiles.GetFfconcatPath(1, camera));
            content.ShouldContain(clipFiles.GetFfconcatPath(2, camera));
        }
    }

    [Fact]
    public void Build_ZeroFrontDuration_UsesContinuousRearCamera()
    {
        // A chunk whose moov survived but reports zero length (an interrupted write) parses cleanly, so only the positive-duration check keeps it out.
        // Left in, it would occupy no media time while still claiming a slot, putting two chunks at the same position.
        using var clipFiles = TestClipFiles.Create(chunkCount: 3);
        File.WriteAllBytes(clipFiles.GetPath(1, CameraNames.Front), TestMp4.BuildWithDuration(TimeSpan.Zero));

        var mediaSource = Build(clipFiles.Clip);

        mediaSource.AutoExcludedChunkIndices.ShouldBeEmpty();
        mediaSource.ReferenceCamera.ShouldBe(CameraNames.Back);
        mediaSource.Duration.ShouldBe(TimeSpan.FromSeconds(180));
        mediaSource.DurationOf(CameraNames.Front).ShouldBe(TimeSpan.FromSeconds(60));
        File.ReadAllText(mediaSource.CameraPlaylistPaths[CameraNames.Front]).ShouldNotContain(clipFiles.GetFfconcatPath(2, CameraNames.Front));
    }

    [Fact]
    public void Build_ImplausibleFrontDuration_UsesContinuousRearCamera()
    {
        // A corrupt header can report an absurd but representable duration; trusted, it stretched the timeline by hours of footage that isn't there.
        using var clipFiles = TestClipFiles.Create(chunkCount: 3);
        File.WriteAllBytes(clipFiles.GetPath(1, CameraNames.Front), TestMp4.Build(version: 0, timescale: 1, duration: uint.MaxValue));

        var mediaSource = Build(clipFiles.Clip);

        mediaSource.AutoExcludedChunkIndices.ShouldBeEmpty();
        mediaSource.ReferenceCamera.ShouldBe(CameraNames.Back);
        mediaSource.Duration.ShouldBe(TimeSpan.FromSeconds(180));
        mediaSource.DurationOf(CameraNames.Front).ShouldBe(TimeSpan.FromSeconds(60));
        File.ReadAllText(mediaSource.CameraPlaylistPaths[CameraNames.Front]).ShouldNotContain(clipFiles.GetFfconcatPath(2, CameraNames.Front));
    }

    [Fact]
    public void Build_MissingMiddleFront_UsesContinuousRearWithoutShiftingFront()
    {
        using var clipFiles = TestClipFiles.Create(chunkCount: 3);
        File.Delete(clipFiles.GetPath(1, CameraNames.Front));
        var chunkWithoutFront = new CamChunk(
            clipFiles.Clip.Chunks[1].Timestamp,
            clipFiles.Clip.Chunks[1].Files.Values.Where(f => f.Camera != CameraNames.Front));
        var chunks = clipFiles.Clip.Chunks.ToList();
        chunks[1] = chunkWithoutFront;
        var clip = new CamClip(clipFiles.Clip.FullPath, clipFiles.Clip.Name, clipFiles.Clip.Timestamp, chunks, camEvent: null);

        var mediaSource = Build(clip);

        mediaSource.AutoExcludedChunkIndices.ShouldBeEmpty();
        mediaSource.ReferenceCamera.ShouldBe(CameraNames.Back);
        mediaSource.Duration.ShouldBe(TimeSpan.FromSeconds(180));
        mediaSource.DurationOf(CameraNames.Front).ShouldBe(TimeSpan.FromSeconds(60));
        File.ReadAllText(mediaSource.CameraPlaylistPaths[CameraNames.Front]).ShouldNotContain(clipFiles.GetFfconcatPath(2, CameraNames.Front));
    }

    [Fact]
    public void Build_SideFileUnprobeable_TruncatesOnlyThatCamera()
    {
        using var clipFiles = TestClipFiles.Create(chunkCount: 3);

        // Corrupt chunk 1's back-camera file only; the shared timeline is front-driven and must be unaffected, while the back playlist truncates at the unreadable file.
        File.WriteAllBytes(clipFiles.GetPath(1, CameraNames.Back), TestMp4.GarbageBytes);

        var mediaSource = Build(clipFiles.Clip);

        mediaSource.AutoExcludedChunkIndices.ShouldBeEmpty();
        mediaSource.Duration.ShouldBe(TimeSpan.FromSeconds(180));
        mediaSource.ChunkStarts.Count.ShouldBe(3);

        var backContent = File.ReadAllText(mediaSource.CameraPlaylistPaths[CameraNames.Back]);
        backContent.ShouldContain(clipFiles.GetFfconcatPath(0, CameraNames.Back));
        backContent.ShouldNotContain(clipFiles.GetFfconcatPath(1, CameraNames.Back));
        backContent.ShouldNotContain(clipFiles.GetFfconcatPath(2, CameraNames.Back));

        var frontContent = File.ReadAllText(mediaSource.CameraPlaylistPaths[CameraNames.Front]);
        frontContent.ShouldContain(clipFiles.GetFfconcatPath(0, CameraNames.Front));
        frontContent.ShouldContain(clipFiles.GetFfconcatPath(1, CameraNames.Front));
        frontContent.ShouldContain(clipFiles.GetFfconcatPath(2, CameraNames.Front));
    }

    [Fact]
    public void Build_TruncatedFrontWithAReadableNumberedCopy_PlaysTheCopy()
    {
        // A single-chunk clip used to fail with "No front camera footage found." while an intact front-2.mp4 sat beside the damaged original.
        using var temp = new TempDirectory();
        temp.Write("2025-04-11_14-34-07-front.mp4", TestMp4.BuildTruncated(keepBytes: 30));
        var copyPath = temp.Write("2025-04-11_14-34-07-front-2.mp4", TestMp4.BuildWithDuration(TimeSpan.FromSeconds(60)));
        var clip = CamClip.Map(temp.Path);

        var mediaSource = Build(clip);

        mediaSource.AutoExcludedChunkIndices.ShouldBeEmpty();
        mediaSource.Duration.ShouldBe(TimeSpan.FromSeconds(60));
        File.ReadAllText(mediaSource.CameraPlaylistPaths[CameraNames.Front]).ShouldContain(FfconcatMediaSourceBuilder.EscapeConcatPath(copyPath));
    }

    [Fact]
    public void Build_SideCamerasEndingEarly_ReportWhereEachCamerasFootageEnds()
    {
        // A player seeked past the end of its own footage has no frame to land on, so each camera's end must be known, not just the front's.
        // Tesla's side files often stop a few hundred milliseconds before the front file of the same minute, and an unreadable file truncates a camera outright.
        using var clipFiles = TestClipFiles.Create(chunkCount: 2);
        File.WriteAllBytes(clipFiles.GetPath(1, CameraNames.LeftRepeater), TestMp4.BuildWithDuration(TimeSpan.FromSeconds(59.4)));
        File.WriteAllBytes(clipFiles.GetPath(1, CameraNames.Back), TestMp4.GarbageBytes);

        var mediaSource = Build(clipFiles.Clip);

        mediaSource.Duration.ShouldBe(TimeSpan.FromSeconds(120));
        mediaSource.DurationOf(CameraNames.Front).ShouldBe(TimeSpan.FromSeconds(120));
        mediaSource.DurationOf(CameraNames.LeftRepeater).ShouldBe(TimeSpan.FromSeconds(119.4));
        mediaSource.DurationOf(CameraNames.Back).ShouldBe(TimeSpan.FromSeconds(60));
        mediaSource.DurationOf(CameraNames.RightRepeater).ShouldBe(TimeSpan.FromSeconds(120));
    }

    // --- Chunks whose probed durations differ from their nominal one-minute spacing ---

    [Fact]
    public void Build_HeterogeneousChunkDurations_AccumulatesChunkStarts()
    {
        // Real chunks are not all a tidy 60s -- the last one before an ignition-off is short -- so each chunk must start where the previous one actually ended, not at a nominal multiple.
        using var clipFiles = TestClipFiles.Create(
            chunkCount: 3,
            chunkDurations: [TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(30)]);

        var mediaSource = Build(clipFiles.Clip);

        mediaSource.ChunkStarts.ShouldBe([TimeSpan.Zero, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(105)]);
        mediaSource.Duration.ShouldBe(TimeSpan.FromSeconds(135));
    }

    [Fact]
    public void Build_ShortChunkFollowedByNextNominalChunk_ProducesAGap()
    {
        // Chunk 0 stops recording 45s in, yet chunk 1 still begins on the minute: 15s of wall clock has no footage at all.
        // That is a real discontinuity even though both chunks are present.
        using var clipFiles = TestClipFiles.Create(
            chunkCount: 2,
            chunkDurations: [TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(60)]);

        var mediaSource = Build(clipFiles.Clip);

        mediaSource.GapPositions.ShouldBe([TimeSpan.FromSeconds(45)]);
    }

    [Fact]
    public void ToMediaTime_AfterAShortChunk_UsesProbedNotNominalOffsets()
    {
        using var clipFiles = TestClipFiles.Create(
            chunkCount: 2,
            chunkDurations: [TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(60)]);

        var mediaSource = Build(clipFiles.Clip);

        // Chunk 1 begins 60s after chunk 0 on the wall clock but only 45s into the media, so an event 10s into it sits at 55s; seeking to the nominal 70s would overshoot the moment.
        var instant = clipFiles.Clip.Chunks[1].Timestamp.AddSeconds(10);

        mediaSource.ToMediaTime(instant).ShouldBe(TimeSpan.FromSeconds(55));
    }

    // --- Gap-aware timeline: GapPositions and ToMediaTime ---

    [Fact]
    public void Build_ContiguousClip_HasNoGapPositions()
    {
        using var clipFiles = TestClipFiles.Create(chunkCount: 3);

        var mediaSource = Build(clipFiles.Clip);

        mediaSource.GapPositions.ShouldBeEmpty();
    }

    [Fact]
    public void Build_MissingMiddleChunk_ProducesOneGapAtTheRightMediaTime()
    {
        // Chunk 1 (which would start at wall-clock +60s) is entirely absent from the clip -- as if deleted from disk -- so chunk 2's timestamp (+180s, i.e. a 2-minute jump from chunk 0's end at +60s) leaves a wall-clock gap the builder never even sees as an exclusion.
        using var clipFiles = TestClipFiles.Create(chunkCount: 1);
        var firstTimestamp = clipFiles.Clip.Chunks[0].Timestamp;
        var laterTimestamp = firstTimestamp.AddMinutes(3);

        var laterChunkDir = clipFiles.RootPath;
        var files = CameraNames.All.Select(camera =>
        {
            var path = Path.Combine(laterChunkDir, $"{laterTimestamp:yyyy-MM-dd_HH-mm-ss}-{camera}.mp4");
            File.WriteAllBytes(path, TestMp4.BuildWithDuration(TimeSpan.FromSeconds(60)));
            return new CamFile(path, laterTimestamp, camera);
        });
        var laterChunk = new CamChunk(laterTimestamp, files);

        var clip = new CamClip(
            clipFiles.Clip.FullPath,
            clipFiles.Clip.Name,
            clipFiles.Clip.Timestamp,
            [clipFiles.Clip.Chunks[0], laterChunk],
            camEvent: null);

        var mediaSource = Build(clip);

        // Chunk 0 is 60s of media, starting at media time 0; the second included chunk starts right after it at media time 60s, regardless of the 3-minute wall-clock jump.
        mediaSource.ChunkStarts.ShouldBe([TimeSpan.Zero, TimeSpan.FromSeconds(60)]);
        mediaSource.GapPositions.ShouldBe([TimeSpan.FromSeconds(60)]);
    }

    [Fact]
    public void ToMediaTime_InstantInsideFirstChunk_MapsToOffsetWithinIt()
    {
        using var clipFiles = TestClipFiles.Create(chunkCount: 2);
        var mediaSource = Build(clipFiles.Clip);

        var instant = clipFiles.Clip.Chunks[0].Timestamp.AddSeconds(15);

        mediaSource.ToMediaTime(instant).ShouldBe(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void ToMediaTime_InstantInsideChunkAfterAGap_MapsToThatChunksMediaOffset()
    {
        using var clipFiles = TestClipFiles.Create(chunkCount: 3);
        File.Delete(clipFiles.GetPath(1, CameraNames.Front));
        var chunks = new List<CamChunk> { clipFiles.Clip.Chunks[0], clipFiles.Clip.Chunks[2] };
        var clip = new CamClip(clipFiles.Clip.FullPath, clipFiles.Clip.Name, clipFiles.Clip.Timestamp, chunks, camEvent: null);

        var mediaSource = Build(clip);

        // Chunk 2's wall-clock timestamp is +120s; it lands at media time 60s (right after chunk 0).
        var instant = clipFiles.Clip.Chunks[2].Timestamp.AddSeconds(10);

        mediaSource.ToMediaTime(instant).ShouldBe(TimeSpan.FromSeconds(70));
    }

    [Fact]
    public void ToMediaTime_InstantInsideTheGap_SnapsForwardToNextChunkStart()
    {
        using var clipFiles = TestClipFiles.Create(chunkCount: 3);
        File.Delete(clipFiles.GetPath(1, CameraNames.Front));
        var chunks = new List<CamChunk> { clipFiles.Clip.Chunks[0], clipFiles.Clip.Chunks[2] };
        var clip = new CamClip(clipFiles.Clip.FullPath, clipFiles.Clip.Name, clipFiles.Clip.Timestamp, chunks, camEvent: null);

        var mediaSource = Build(clip);

        // An instant that falls between chunk 0's probed end (+60s) and chunk 2's timestamp (+120s) has no media time of its own; it snaps forward to where footage resumes.
        var instantInsideGap = clipFiles.Clip.Chunks[0].Timestamp.AddSeconds(90);

        mediaSource.ToMediaTime(instantInsideGap).ShouldBe(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public void ToMediaTime_InstantInsideExcludedLeadingChunk_SnapsForwardToMediaTimeZero()
    {
        // Chunk 0 is excluded (e.g. corrupt), so the surviving footage begins at chunk 1. An event that fired during chunk 0's window sits in a LEADING gap and must snap forward to where footage resumes -- media time zero -- just like an instant inside a mid-clip gap.
        using var clipFiles = TestClipFiles.Create(chunkCount: 3);
        var mediaSource = Build(clipFiles.Clip, new HashSet<int> { 0 });

        var instantInsideExcludedChunk = clipFiles.Clip.Chunks[0].Timestamp.AddSeconds(30);

        mediaSource.ToMediaTime(instantInsideExcludedChunk).ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public void ToMediaTime_InstantBeforeClipStart_StaysNullEvenWithExcludedLeadingChunk()
    {
        // Clock skew: earlier than the clip ever recorded stays unmapped -- the leading-gap snap only covers instants at or after the clip's original start.
        using var clipFiles = TestClipFiles.Create(chunkCount: 3);
        var mediaSource = Build(clipFiles.Clip, new HashSet<int> { 0 });

        var instant = clipFiles.Clip.Chunks[0].Timestamp.AddSeconds(-1);

        mediaSource.ToMediaTime(instant).ShouldBeNull();
    }

    [Fact]
    public void ToMediaTime_EventStampedJustAfterClipEnd_MapsToTheEndOfTheFootage()
    {
        using var clipFiles = TestClipFiles.Create(chunkCount: 2);
        var mediaSource = Build(clipFiles.Clip);

        // Real saved clips put their event up to about 1.9 s past the last chunk's probed end, because Tesla stamps the save moment and both timestamps are truncated to whole seconds.
        var instant = clipFiles.Clip.Chunks[1].Timestamp.AddSeconds(61.88);

        mediaSource.ToMediaTime(instant).ShouldBe(mediaSource.Duration);
    }

    [Fact]
    public void ToMediaTime_InstantFarPastClipEnd_ReturnsNull()
    {
        using var clipFiles = TestClipFiles.Create(chunkCount: 2);
        var mediaSource = Build(clipFiles.Clip);

        var instant = clipFiles.Clip.Chunks[1].Timestamp.AddSeconds(90);

        mediaSource.ToMediaTime(instant).ShouldBeNull();
    }

    private ClipMediaSource Build(CamClip clip, IReadOnlySet<int> excluded = null) =>
        _playlists.CreateBuilder().Build(clip, excluded);

    public void Dispose() => _playlists.Dispose();
}
