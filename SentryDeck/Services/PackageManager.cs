using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Serilog;

namespace SentryDeck;

/// <summary>
/// Locates and installs the FFmpeg binaries required by Flyleaf.
/// </summary>
public static class PackageManager
{
    private const string FFmpegReleaseBranch = "9.0";
    private static readonly string FFmpegBinFolderName = $"ffmpeg-{FFmpegReleaseBranch}-bin";

    internal static bool HasExistingInstallation => Directory.Exists(Path.Combine(FFmpegInstallRoot, FFmpegBinFolderName));

    private static string FFmpegInstallRoot => AppContext.BaseDirectory;

    private static readonly string[] RequiredFiles =
    [
        "ffmpeg.exe", "avcodec-63.dll", "avdevice-63.dll", "avfilter-12.dll", "avformat-63.dll",
        "avutil-61.dll", "swresample-7.dll", "swscale-10.dll",
    ];

    private sealed record Package(string Url, string Sha256);

    private static Package PinnedPackage(string platform) => new(
        $"https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/autobuild-2026-10-31-12-59/ffmpeg-n9.0.2-39-g7adfbe40dc-{platform}-gpl-shared-9.0.zip",
        platform == "win64"
            ? "1d9823c35c7a7e2f54d1438cf61030d6efabe3278de01c191309d1e828bb74df"
            : "f6b7927191e11fe20b88785e5549703f58326d2ab1b35291d94e21f7cead7a17");

    // Upstream retires older builds. Only accept a shared build of the same major ABI with a published digest.
    internal static (string Name, string Digest) SelectCompatibleAsset(JsonElement release, string platform)
    {
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString();
            if (name is null || !name.StartsWith("ffmpeg-n9.", StringComparison.Ordinal))
                continue;

            var version = name["ffmpeg-n".Length..].Split('-')[0];
            if (Version.TryParse(version, out _) && name == $"ffmpeg-n{version}-latest-{platform}-gpl-shared-{version}.zip"
                && asset.TryGetProperty("digest", out var digest) && digest.GetString() is { Length: 71 } hash
                && hash.StartsWith("sha256:", StringComparison.Ordinal))
            {
                return (name, hash[7..]);
            }
        }

        throw new HttpRequestException("No compatible FFmpeg build is available.", null, HttpStatusCode.NotFound);
    }

    private static async Task<Package> DownloadPackage(HttpClient client, string platform, string path, CancellationToken token)
    {
        var package = PinnedPackage(platform);
        using var pinned = await client.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, token);
        if (pinned.StatusCode == HttpStatusCode.NotFound)
        {
            const string repo = "FFmpeg-Builds/FFmpeg-Builds";
            var release = await client.GetFromJsonAsync<JsonElement>($"https://api.github.com/repos/{repo}/releases/latest", token);
            var (name, digest) = SelectCompatibleAsset(release, platform);
            package = new Package($"https://github.com/{repo}/releases/download/latest/{name}", digest);
        }

        using var response = pinned.StatusCode == HttpStatusCode.NotFound
            ? await client.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, token)
            : pinned;
        response.EnsureSuccessStatusCode();
        await using var file = File.Create(path);
        await response.Content.CopyToAsync(file, token);
        file.Position = 0;
        var actual = await SHA256.HashDataAsync(file, token);
        if (!Convert.ToHexString(actual).Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The FFmpeg download failed its integrity check.");

        Log.Information("Verified FFmpeg archive. Url={Url}; Bytes={Bytes}", package.Url, file.Length);
        return package;
    }

    internal static int ExtractFFmpegBin(string zipFilePath, string destinationBinPath, string archiveRoot)
    {
        if (Directory.Exists(destinationBinPath))
        {
            Directory.Delete(destinationBinPath, true);
        }

        Directory.CreateDirectory(destinationBinPath);
        var extractedFileCount = 0;

        var binPrefix = $"{archiveRoot}/bin/";
        using var archive = ZipFile.OpenRead(zipFilePath);
        foreach (var entry in archive.Entries)
        {
            if (!entry.FullName.StartsWith(binPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relativePath = entry.FullName[binPrefix.Length..];
            if (string.IsNullOrEmpty(relativePath) || string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            var outputPath = Path.Combine(destinationBinPath, relativePath);

            // Entry names come straight out of a downloaded archive, and the destination sits next to the app's own binaries, so a name that walks up with ".." would overwrite them.
            // Checked before the directory is created so the escaping path is never materialized.
            var fullOutputPath = Path.GetFullPath(outputPath);
            if (!fullOutputPath.StartsWith(Path.GetFullPath(destinationBinPath) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                Log.Warning("Skipping archive entry that escapes the destination. Entry={Entry}", entry.FullName);
                continue;
            }

            var outputDir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(outputDir))
            {
                Directory.CreateDirectory(outputDir);
            }

            entry.ExtractToFile(outputPath, true);
            extractedFileCount++;
        }

        return extractedFileCount;
    }

    /// <summary>
    /// Downloads the supported shared FFmpeg build and extracts its bin folder.
    /// </summary>
    public static async Task DownloadAndExtractFFmpeg()
    {
        var destinationBinPath = Path.Combine(FFmpegInstallRoot, FFmpegBinFolderName);
        var platform = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "win64",
            Architecture.Arm64 => "winarm64",
            _ => throw new NotSupportedException($"FFmpeg download is not supported for {RuntimeInformation.ProcessArchitecture}."),
        };
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SentryDeck/1.0");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var tempPath = Path.GetTempFileName();
        var staging = Path.Combine(FFmpegInstallRoot, $".ffmpeg-{Guid.NewGuid():N}");

        try
        {
            var package = await DownloadPackage(client, platform, tempPath, timeout.Token).ConfigureAwait(false);
            var archiveRoot = Path.GetFileNameWithoutExtension(new Uri(package.Url).AbsolutePath);
            ExtractFFmpegBin(tempPath, staging, archiveRoot);
            if (!IsComplete(staging))
                throw new InvalidDataException("The archive does not contain the required FFmpeg libraries for this PC.");

            // Keep unrelated files intact when repairing a manual or interrupted installation.
            Directory.CreateDirectory(destinationBinPath);
            foreach (var path in Directory.GetFiles(staging))
                File.Move(path, Path.Combine(destinationBinPath, Path.GetFileName(path)), overwrite: true);

            RemoveSupersededFFmpegDirectories(FFmpegInstallRoot, FFmpegBinFolderName);
        }
        finally
        {
            File.Delete(tempPath);
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    /// <summary>
    /// Deletes FFmpeg folders left behind by earlier release branches.
    /// Every branch installs into a folder of its own next to the app, so an upgrade otherwise leaves the previous build (about 200 MB unpacked) sitting there forever with nothing that will ever load it again.
    /// Only runs after a successful install, and a folder that refuses to delete is logged rather than failing the install: the new binaries are already in place and usable.
    /// </summary>
    internal static int RemoveSupersededFFmpegDirectories(string installRoot, string currentBinFolderName)
    {
        var removedCount = 0;

        // Materialized before the first delete: enumerating a directory while removing entries from it is not something to rely on.
        foreach (var directory in Directory.GetDirectories(installRoot, "ffmpeg-*-bin"))
        {
            if (string.Equals(Path.GetFileName(directory), currentBinFolderName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                // Only clean up older release folders that contain nothing but FFmpeg binaries.
                var parts = Path.GetFileName(directory).Split('-');
                if (parts.Length != 3 || !Version.TryParse(parts[1], out var version)
                    || version >= Version.Parse(FFmpegReleaseBranch)
                    || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                var files = Directory.GetFiles(directory);
                if (files.Any(file => !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(file),
                    @"^(ff(mpeg|play|probe)\.exe|(av(codec|device|filter|format|util)|sw(resample|scale)|postproc)-\d+\.dll)$"))
                    || Directory.EnumerateDirectories(directory).Any())
                {
                    continue;
                }

                foreach (var file in files)
                    File.Delete(file);

                Directory.Delete(directory);
                removedCount++;
                Log.Information("Removed superseded FFmpeg binaries. Directory={Directory}", directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "Failed to remove superseded FFmpeg binaries. Directory={Directory}", directory);
            }
        }

        return removedCount;
    }

    /// <summary>
    /// Explains a failed FFmpeg download in words the user can act on, ending with how to install FFmpeg by hand.
    /// The exception's own text names sockets and IP addresses, which tells nobody what to try next; the caller logs the exception itself for diagnosis.
    /// </summary>
    internal static string DescribeDownloadFailure(Exception exception)
    {
        var cause = exception switch
        {
            HttpRequestException { StatusCode: HttpStatusCode.NotFound } =>
                "GitHub no longer has the required FFmpeg package. Check for a Sentry Deck update or install FFmpeg manually.",
            HttpRequestException { StatusCode: { } status } =>
                $"GitHub returned HTTP {(int)status} while downloading FFmpeg. Try again later.",
            _ when IsNetworkFailure(exception) =>
                "Sentry Deck couldn't download FFmpeg. Check that this PC is online and that no proxy or firewall blocks github.com, then try again.",
            UnauthorizedAccessException =>
                "Sentry Deck couldn't save FFmpeg in its own folder. Move Sentry Deck to a folder you can write to, then try again.",
            IOException =>
                "Sentry Deck couldn't save FFmpeg. Check that the drive has free space, then try again.",
            _ => $"Sentry Deck couldn't install FFmpeg ({exception.Message}). Try again.",
        };

        // Named the way the builds are on the download page, since FindFFmpegDirectory ignores one for the other architecture.
        var platform = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "winarm64" : "win64";

        return $"{cause}\n\nTo install it yourself, copy the contents of the bin folder of an FFmpeg {FFmpegReleaseBranch} {platform} shared build into {Path.Combine(FFmpegInstallRoot, FFmpegBinFolderName)} and restart Sentry Deck.";
    }

    // A dropped connection can surface while the body streams to disk, as an IOException wrapping the socket error, so the whole chain is searched rather than only the outer type.
    private static bool IsNetworkFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException or HttpIOException or SocketException or TimeoutException or TaskCanceledException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the installed FFmpeg bin directory, or null when it is missing or built for another architecture.
    /// </summary>
    /// <remarks>
    /// Arm64 Windows also runs the x64 build, and both builds install to the same folder, so moving from one to the other leaves FFmpeg for the wrong architecture next to the exe.
    /// Its libraries can't load into this process, and once Flyleaf has failed to start, starting it again in the same process reports success without loading FFmpeg, so playback stayed broken even after the download replaced it.
    /// Counting it as missing sends it down the first-run path instead, where the download comes before Flyleaf ever starts.
    /// </remarks>
    public static string FindFFmpegDirectory()
    {
        var binPath = Path.Combine(FFmpegInstallRoot, FFmpegBinFolderName);
        var exePath = Path.Combine(binPath, "ffmpeg.exe");

        if (!File.Exists(exePath))
        {
            return null;
        }

        if (!IsComplete(binPath))
        {
            Log.Warning("Ignoring incomplete or incompatible FFmpeg installation. Directory={Directory}; ProcessArchitecture={ProcessArchitecture}", binPath, RuntimeInformation.ProcessArchitecture);
            return null;
        }

        return binPath;
    }

    internal static bool IsComplete(string directory) =>
        RequiredFiles.All(name => IsBuiltFor(Path.Combine(directory, name), RuntimeInformation.ProcessArchitecture));

    /// <summary>
    /// Whether the executable at <paramref name="path"/> is built for <paramref name="architecture"/>, going by the machine type in its PE header.
    /// An unreadable or truncated file counts as not built for it.
    /// </summary>
    internal static bool IsBuiltFor(string path, Architecture architecture)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new PEReader(stream);
            var headers = reader.PEHeaders;
            return headers.PEHeader is not null &&
                (architecture, headers.CoffHeader.Machine) is (Architecture.X64, Machine.Amd64) or (Architecture.Arm64, Machine.Arm64);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return false;
        }
    }
}
