using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SentryDeck.Tests;

public sealed class PackageManagerTests : IDisposable
{
    private const string ArchiveRoot = "ffmpeg-n9.0-latest-win64-gpl-shared-9.0";

    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"SentryDeckTests-{Guid.NewGuid():N}")).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // Nested below the scratch root so everything a test writes lands inside the directory Dispose deletes.
    private string DestinationBinPath => Path.Combine(_root, "install", "ffmpeg-bin");

    private string WriteArchive(params string[] entryNames)
    {
        var zipPath = Path.Combine(_root, $"{Guid.NewGuid():N}.zip");
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);

        foreach (var entryName in entryNames)
        {
            var entry = archive.CreateEntry(entryName);

            // A name ending in "/" is a bare directory entry, which real FFmpeg archives carry.
            if (entryName.EndsWith('/'))
            {
                continue;
            }

            using var stream = entry.Open();
            stream.Write("payload"u8);
        }

        return zipPath;
    }

    [Fact]
    public void SelectCompatibleAsset_RetiredBuild_RequiresMatchingArchitectureAbiAndDigest()
    {
        var digest = new string('a', 64);
        var name = "ffmpeg-n9.1-latest-winarm64-gpl-shared-9.1.zip";
        var release = JsonSerializer.SerializeToElement(new
        {
            assets = new[]
            {
                new { name = "ffmpeg-n10.0-latest-winarm64-gpl-shared-10.0.zip", digest = $"sha256:{digest}" },
                new { name = "ffmpeg-n9.1-latest-win64-gpl-shared-9.1.zip", digest = "" },
                new { name, digest = $"sha256:{digest}" },
            },
        });

        PackageManager.SelectCompatibleAsset(release, "winarm64").ShouldBe((name, digest));
        Should.Throw<HttpRequestException>(() => PackageManager.SelectCompatibleAsset(release, "win64"));
    }

    [Fact]
    public void DescribeDownloadFailure_RetiredAsset_ExplainsPackageAvailability()
    {
        var message = PackageManager.DescribeDownloadFailure(new HttpRequestException(null, null, HttpStatusCode.NotFound));
        message.ShouldContain("update");
        message.ShouldNotContain("firewall");
    }

    [Fact]
    public void IsComplete_OnlyExecutable_RejectsPartialInstallation()
    {
        File.Copy(Environment.ProcessPath, Path.Combine(_root, "ffmpeg.exe"));
        PackageManager.IsComplete(_root).ShouldBeFalse();
    }

    [Fact]
    public void ExtractFFmpegBin_SkipsEntriesOutsideTheBinPrefix()
    {
        var zipPath = WriteArchive(
            $"{ArchiveRoot}/bin/",
            $"{ArchiveRoot}/bin/ffmpeg.exe",
            $"{ArchiveRoot}/bin/sub/avcodec.dll",
            $"{ArchiveRoot}/doc/README");

        var extracted = PackageManager.ExtractFFmpegBin(zipPath, DestinationBinPath, ArchiveRoot);

        // Only the two real binaries count.
        // The returned count is the only signal the caller logs, so a bare directory entry inflating it would make an unusable install look successful.
        extracted.ShouldBe(2);
        File.Exists(Path.Combine(DestinationBinPath, "ffmpeg.exe")).ShouldBeTrue();
        Directory.GetFiles(DestinationBinPath, "README", SearchOption.AllDirectories).ShouldBeEmpty();
    }

    [Fact]
    public void ExtractFFmpegBin_MatchesThePrefixCaseInsensitively()
    {
        // The prefix is derived from the download URL, not from the archive, so a casing mismatch between the two would otherwise leave an empty bin folder and no FFmpeg at all.
        var zipPath = WriteArchive($"{ArchiveRoot.ToUpperInvariant()}/BIN/ffmpeg.exe");

        var extracted = PackageManager.ExtractFFmpegBin(zipPath, DestinationBinPath, ArchiveRoot);

        extracted.ShouldBe(1);
        File.Exists(Path.Combine(DestinationBinPath, "ffmpeg.exe")).ShouldBeTrue();
    }

    [Fact]
    public void ExtractFFmpegBin_RejectsEntriesThatEscapeTheDestination()
    {
        // Entry names come verbatim out of a downloaded archive and the destination sits next to the app's own binaries, so a "../" walk must be dropped rather than written.
        // Forward slashes because that is what the ZIP format mandates and what the real builds emit.
        var zipPath = WriteArchive(
            $"{ArchiveRoot}/bin/ffmpeg.exe",
            $"{ArchiveRoot}/bin/../../evil.dll");

        var extracted = PackageManager.ExtractFFmpegBin(zipPath, DestinationBinPath, ArchiveRoot);

        extracted.ShouldBe(1);
        Directory.GetFiles(_root, "evil.dll", SearchOption.AllDirectories).ShouldBeEmpty();
    }

    [Fact]
    public void RemoveSupersededFFmpegDirectories_DeletesOtherBranchesAndKeepsTheCurrentOne()
    {
        // Each FFmpeg release branch installs into a folder of its own, so bumping the branch strands the previous build (about 200 MB unpacked) next to the app with nothing that will ever load it again.
        var installRoot = Directory.CreateDirectory(Path.Combine(_root, "install")).FullName;
        Directory.CreateDirectory(Path.Combine(installRoot, "ffmpeg-9.0-bin"));
        Directory.CreateDirectory(Path.Combine(installRoot, "ffmpeg-8.1-bin"));
        Directory.CreateDirectory(Path.Combine(installRoot, "ffmpeg-7.1-bin"));
        File.WriteAllText(Path.Combine(installRoot, "ffmpeg-8.1-bin", "avcodec-62.dll"), "stale");

        var removed = PackageManager.RemoveSupersededFFmpegDirectories(installRoot, "ffmpeg-9.0-bin");

        removed.ShouldBe(2);
        Directory.Exists(Path.Combine(installRoot, "ffmpeg-9.0-bin")).ShouldBeTrue();
        Directory.Exists(Path.Combine(installRoot, "ffmpeg-8.1-bin")).ShouldBeFalse();
        Directory.Exists(Path.Combine(installRoot, "ffmpeg-7.1-bin")).ShouldBeFalse();
    }

    [Fact]
    public void RemoveSupersededFFmpegDirectories_OlderFolderWithRecording_PreservesTheWholeFolder()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "ffmpeg-8.1-bin")).FullName;
        File.WriteAllText(Path.Combine(folder, "recording.mp4"), "footage");
        File.WriteAllText(Path.Combine(folder, "avcodec-62.dll"), "library");

        PackageManager.RemoveSupersededFFmpegDirectories(_root, "ffmpeg-9.0-bin").ShouldBe(0);

        Directory.GetFiles(folder).Length.ShouldBe(2);
    }

    [Fact]
    public void RemoveSupersededFFmpegDirectories_LeavesEverythingElseAlone()
    {
        // The install root is the app's own folder, so the match has to stay narrow enough that nothing but an FFmpeg install can ever be caught by it.
        var installRoot = Directory.CreateDirectory(Path.Combine(_root, "install")).FullName;
        Directory.CreateDirectory(Path.Combine(installRoot, "ffmpeg-9.0-bin"));
        Directory.CreateDirectory(Path.Combine(installRoot, "logs"));
        Directory.CreateDirectory(Path.Combine(installRoot, "ffmpeg-notes"));
        Directory.CreateDirectory(Path.Combine(installRoot, "runtimes"));

        var removed = PackageManager.RemoveSupersededFFmpegDirectories(installRoot, "ffmpeg-9.0-bin");

        removed.ShouldBe(0);
        Directory.Exists(Path.Combine(installRoot, "logs")).ShouldBeTrue();
        Directory.Exists(Path.Combine(installRoot, "ffmpeg-notes")).ShouldBeTrue();
        Directory.Exists(Path.Combine(installRoot, "runtimes")).ShouldBeTrue();
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("dropped mid-download")]
    [InlineData("timed out")]
    public void DescribeDownloadFailure_NetworkError_SaysWhatToCheckInsteadOfTheSocketError(string failure)
    {
        Exception exception = failure switch
        {
            "refused" => new HttpRequestException("No connection could be made because the target machine actively refused it. (127.0.0.1:9)", new SocketException(10061)),
            "dropped mid-download" => new IOException("Unable to read data from the transport connection.", new SocketException(10054)),
            _ => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 1800 seconds elapsing.", new TimeoutException()),
        };

        var description = PackageManager.DescribeDownloadFailure(exception);

        description.ShouldContain("online");
        description.ShouldContain("proxy or firewall");
        description.ShouldNotContain(exception.Message);
    }

    [Fact]
    public void DescribeDownloadFailure_FolderNotWritable_SuggestsMovingTheApp()
    {
        var description = PackageManager.DescribeDownloadFailure(new UnauthorizedAccessException("Access to the path is denied."));

        description.ShouldContain("folder you can write to");
    }

    [Fact]
    public void DescribeDownloadFailure_UnexpectedError_KeepsItsMessageAsTheOnlyClue()
    {
        var description = PackageManager.DescribeDownloadFailure(new InvalidDataException("End of Central Directory record could not be found."));

        description.ShouldContain("End of Central Directory record could not be found.");
    }

    [Fact]
    public void DescribeDownloadFailure_EndsWithHowToInstallFFmpegByHand()
    {
        // Someone behind a firewall that blocks GitHub can never download it from the app, so the message has to say where a manually downloaded build goes.
        var description = PackageManager.DescribeDownloadFailure(new HttpRequestException("Connection refused"));

        description.ShouldContain(Path.Combine(AppContext.BaseDirectory, "ffmpeg-9.0-bin"));
    }

    [Fact]
    public void ExtractFFmpegBin_ClearsAnExistingDestination()
    {
        // A leftover DLL from an earlier FFmpeg release must not survive alongside the new ones; Flyleaf loads whatever is in this folder and a mixed set fails at load time.
        Directory.CreateDirectory(DestinationBinPath);
        var stalePath = Path.Combine(DestinationBinPath, "avcodec-60.dll");
        File.WriteAllText(stalePath, "stale");

        var zipPath = WriteArchive($"{ArchiveRoot}/bin/ffmpeg.exe");
        PackageManager.ExtractFFmpegBin(zipPath, DestinationBinPath, ArchiveRoot);

        File.Exists(stalePath).ShouldBeFalse();
        File.Exists(Path.Combine(DestinationBinPath, "ffmpeg.exe")).ShouldBeTrue();
    }

    private string WriteExecutable(ushort machine)
    {
        // Keep a complete PE header so a truncated executable cannot pass validation just because its machine field matches.
        var bytes = File.ReadAllBytes(Environment.ProcessPath);
        var peOffset = BitConverter.ToInt32(bytes, 0x3C);
        BitConverter.GetBytes(machine).CopyTo(bytes, peOffset + 4);

        var path = Path.Combine(_root, $"{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Theory]
    [InlineData(0x8664, Architecture.X64, true)]
    [InlineData(0x8664, Architecture.Arm64, false)]
    [InlineData(0xAA64, Architecture.Arm64, true)]
    [InlineData(0xAA64, Architecture.X64, false)]
    public void IsBuiltFor_ComparesThePEMachineTypeWithTheArchitecture(int machine, Architecture architecture, bool expected)
    {
        // An Arm64 process can't load x64 FFmpeg, nor an x64 process Arm64 FFmpeg, so either mismatch has to count as missing.
        PackageManager.IsBuiltFor(WriteExecutable((ushort)machine), architecture).ShouldBe(expected);
    }

    [Fact]
    public void IsBuiltFor_TruncatedFile_IsNotBuiltForAnything()
    {
        // A download cut short leaves a file that can't be read as far as its header, which is as unusable as a missing one.
        var path = Path.Combine(_root, "ffmpeg.exe");
        File.WriteAllText(path, "MZ");

        PackageManager.IsBuiltFor(path, RuntimeInformation.ProcessArchitecture).ShouldBeFalse();
    }
}
