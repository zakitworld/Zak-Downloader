using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DownloadManager.Core;

public enum MediaTool { YtDlp, Ffmpeg, Deno }

public sealed class ToolNotFoundException(MediaTool tool)
    : FileNotFoundException(tool == MediaTool.Deno
        ? "YouTube needs a JavaScript runtime. Install Deno or put a supported Node.js version on PATH."
        : $"{(tool == MediaTool.YtDlp ? "yt-dlp" : "FFmpeg")} was not found. Install it in Tools / Dependencies.")
{
    public MediaTool Tool { get; } = tool;
}

public sealed class ToolManagerService
{
    private const string FfmpegZip = "ffmpeg-release-essentials.zip";
    private const string Gyan = "https://www.gyan.dev/ffmpeg/builds/";
    private static readonly HttpClient client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15)
    }) { Timeout = Timeout.InfiniteTimeSpan };
    public static ToolManagerService Shared { get; } = new(client);

    private readonly HttpClient http;
    private readonly SafePathValidator paths = new();
    private readonly SemaphoreSlim mutation = new(1);
    private readonly string toolsDirectory;

    public ToolManagerService(HttpClient http, string? toolsDirectory = null)
    {
        this.http = http;
        this.toolsDirectory = toolsDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZakDownloader", "Tools");
    }

    public string FindExecutable(MediaTool tool, string? configured = null) =>
        FindExecutable(tool, FileName(tool), configured);

    internal IEnumerable<(string Runtime, string Path)> FindJavaScriptRuntimes()
    {
        foreach (var name in new[] { "deno", "node" })
        {
            string path;
            try { path = FindExecutable(MediaTool.Deno, name + ".exe", null); }
            catch (ToolNotFoundException) { continue; }
            yield return (name, path);
        }
    }

    private string FindExecutable(MediaTool tool, string name, string? configured)
    {
        var explicitPath = configured?.Trim().Trim('"');
        if (explicitPath is { Length: > 0 } && Path.IsPathFullyQualified(explicitPath) && File.Exists(explicitPath))
            return explicitPath;

        try
        {
            var root = EnsureDirectory();
            if (tool == MediaTool.Ffmpeg && ActiveFfmpeg(root) is { } active) return active;
            if (Existing(root, name) is { } managed) return managed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        foreach (var folder in new[] { Path.Combine(AppContext.BaseDirectory, "Assets", "Tools"), AppContext.BaseDirectory })
            if (Existing(folder, name) is { } bundled) return bundled;
        if (WinGetExecutable(Path.Combine(local, "Microsoft", "WinGet", "Packages"), tool, name) is { } winGet)
            return winGet;
        foreach (var folder in new[] { Path.Combine(user, "scoop", "shims"), Path.Combine(common, "chocolatey", "bin") })
            if (Existing(folder, name) is { } package) return package;

        foreach (var scope in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            string? value;
            try { value = Environment.GetEnvironmentVariable("PATH", scope); }
            catch (System.Security.SecurityException) { continue; }
            foreach (var directory in (value ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                if (Existing(Environment.ExpandEnvironmentVariables(directory.Trim().Trim('"')), name) is { } candidate)
                    return candidate;
        }
        throw new ToolNotFoundException(tool);
    }

    public async Task<string> GetLatestVersionAsync(MediaTool tool, CancellationToken token = default)
    {
        if (tool == MediaTool.YtDlp) return await GetYtDlpReleaseAsync(token).ConfigureAwait(false);
        if (tool == MediaTool.Deno) return await GetDenoReleaseAsync(token).ConfigureAwait(false);
        var version = (await ReadTextAsync(new Uri(Gyan + FfmpegZip + ".ver"), token).ConfigureAwait(false)).Trim();
        if (!Version.TryParse(version, out _)) throw new IOException("FFmpeg returned an invalid release version.");
        return version;
    }

    public Task<string> InstallAsync(MediaTool tool, IProgress<double>? progress = null, CancellationToken token = default) =>
        ChangeAsync(tool, selfUpdate: false, progress, token);

    public Task<string> UpdateYtDlpAsync(IProgress<double>? progress = null, CancellationToken token = default) =>
        ChangeAsync(MediaTool.YtDlp, selfUpdate: true, progress, token);

    private async Task<string> ChangeAsync(MediaTool tool, bool selfUpdate, IProgress<double>? progress, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.OSArchitecture is not (Architecture.X64 or Architecture.Arm64))
            throw new PlatformNotSupportedException("Automatic tool installation requires Windows x64. Use Browse to select compatible tools.");
        await mutation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            progress?.Report(0);
            var root = EnsureDirectory();
            var staging = paths.DirectoryPath(Path.Combine(root, ".install-" + Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(staging);
            try
            {
                var result = tool switch
                {
                    MediaTool.YtDlp => await InstallYtDlpAsync(root, staging, selfUpdate, progress, token).ConfigureAwait(false),
                    MediaTool.Ffmpeg => await InstallFfmpegAsync(root, staging, progress, token).ConfigureAwait(false),
                    MediaTool.Deno => await InstallDenoAsync(root, staging, progress, token).ConfigureAwait(false),
                    _ => throw new ArgumentOutOfRangeException(nameof(tool))
                };
                progress?.Report(100);
                return result;
            }
            finally { Directory.Delete(staging, recursive: true); }
        }
        finally { mutation.Release(); }
    }

    private async Task<string> InstallDenoAsync(string root, string staging, IProgress<double>? progress, CancellationToken token)
    {
        var tag = await GetDenoReleaseAsync(token).ConfigureAwait(false);
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "aarch64" : "x86_64";
        var asset = $"deno-{arch}-pc-windows-msvc.zip";
        var release = new Uri($"https://github.com/denoland/deno/releases/download/{tag}/");
        var checksum = ParseDenoChecksum(await ReadTextAsync(
            new Uri(release, asset + ".sha256sum"), token).ConfigureAwait(false), asset);
        var zip = paths.Destination(staging, asset);
        await DownloadAsync(new Uri(release, asset), zip, checksum, progress, token).ConfigureAwait(false);
        var staged = paths.Destination(staging, "deno.exe");
        using (var archive = ZipFile.OpenRead(zip))
        {
            var entries = archive.Entries.Where(entry => entry.FullName == "deno.exe").ToArray();
            if (entries.Length != 1 || entries[0].Length is <= 0 or > 400 * 1024 * 1024 ||
                (entries[0].ExternalAttributes >> 16 & 0xf000) == 0xa000 ||
                (entries[0].ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The Deno archive does not contain a valid executable.");
            await using var input = entries[0].Open();
            await using var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous);
            await input.CopyToAsync(output, token).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
        }
        var destination = paths.Destination(root, "deno.exe");
        SafePathValidator.ValidateFile(destination);
        token.ThrowIfCancellationRequested();
        File.Move(staged, destination, overwrite: true);
        return destination;
    }

    private async Task<string> GetDenoReleaseAsync(CancellationToken token)
    {
        using var json = JsonDocument.Parse(await ReadTextAsync(
            new Uri("https://api.github.com/repos/denoland/deno/releases/latest"), token).ConfigureAwait(false));
        var tag = json.RootElement.GetProperty("tag_name").GetString();
        if (tag is null || !tag.StartsWith('v') || !Version.TryParse(tag[1..], out _))
            throw new IOException("GitHub returned an invalid Deno release tag.");
        return tag;
    }

    private async Task<string> InstallYtDlpAsync(string root, string staging, bool selfUpdate,
        IProgress<double>? progress, CancellationToken token)
    {
        var tag = await GetYtDlpReleaseAsync(token).ConfigureAwait(false);
        var release = new Uri($"https://github.com/yt-dlp/yt-dlp/releases/download/{tag}/");
        var name = FileName(MediaTool.YtDlp);
        var checksum = ParseChecksum(await ReadTextAsync(new Uri(release, "SHA2-256SUMS"), token).ConfigureAwait(false), name);
        var destination = paths.Destination(root, name);
        SafePathValidator.ValidateFile(destination);
        if (File.Exists(destination) && await MatchesAsync(destination, checksum, token).ConfigureAwait(false)) return destination;
        var staged = paths.Destination(staging, name);

        if (selfUpdate && File.Exists(destination))
        {
            var current = await new YtDlpService { ConfiguredPath = destination }.GetStatusAsync(token).ConfigureAwait(false);
            // Older Windows bundles used an affected CA bundle. Replace them via the verified downloader.
            if (DateOnly.TryParseExact(current.Version?.Trim(), "yyyy.MM.dd",
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var version) &&
                version >= new DateOnly(2026, 10, 21))
            {
                File.Copy(destination, staged);
                try
                {
                    await YtDlpService.ExecuteAsync(staged, ["--ignore-config", "-U"], _ => { }, staging, token).ConfigureAwait(false);
                    if (await MatchesAsync(staged, checksum, token).ConfigureAwait(false))
                    {
                        token.ThrowIfCancellationRequested();
                        File.Move(staged, destination, overwrite: true);
                        return destination;
                    }
                }
                catch (IOException) when (!token.IsCancellationRequested) { }
                File.Delete(staged);
            }
        }
        await DownloadAsync(new Uri(release, name), staged, checksum, progress, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        File.Move(staged, destination, overwrite: true);
        return destination;
    }

    private async Task<string> InstallFfmpegAsync(string root, string staging, IProgress<double>? progress, CancellationToken token)
    {
        var archive = new Uri(Gyan + FfmpegZip);
        var hash = ParseChecksum(await ReadTextAsync(new Uri(archive + ".sha256"), token).ConfigureAwait(false), null);
        var releaseName = "ffmpeg-" + hash.ToLowerInvariant();
        try
        {
            if (ActiveFfmpeg(root) is { } current &&
                Path.GetFileName(Path.GetDirectoryName(current))?.StartsWith(releaseName, StringComparison.Ordinal) == true)
                return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var releaseDirectory = paths.DirectoryPath(Path.Combine(root, releaseName));
        var ffmpeg = paths.Destination(releaseDirectory, "ffmpeg.exe");
        var ffprobe = paths.Destination(releaseDirectory, "ffprobe.exe");
        if (!File.Exists(ffmpeg) || !File.Exists(ffprobe))
        {
            var zip = paths.Destination(staging, FfmpegZip);
            await DownloadAsync(archive, zip, hash, progress, token).ConfigureAwait(false);
            var pair = paths.DirectoryPath(Path.Combine(staging, "bin"));
            Directory.CreateDirectory(pair);
            await ExtractFfmpegAsync(zip, pair, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // A damaged version directory is never selected while replacing it.
            if (Directory.Exists(releaseDirectory))
            {
                releaseName += "-" + Guid.NewGuid().ToString("N");
                releaseDirectory = paths.DirectoryPath(Path.Combine(root, releaseName));
                ffmpeg = paths.Destination(releaseDirectory, "ffmpeg.exe");
                ffprobe = paths.Destination(releaseDirectory, "ffprobe.exe");
            }
            Directory.Move(pair, releaseDirectory);
        }
        SafePathValidator.ValidateFile(ffmpeg);
        SafePathValidator.ValidateFile(ffprobe);
        var marker = paths.Destination(staging, "ffmpeg-current.txt");
        await File.WriteAllTextAsync(marker, releaseName, token).ConfigureAwait(false);
        var active = paths.Destination(root, "ffmpeg-current.txt");
        SafePathValidator.ValidateFile(active);
        token.ThrowIfCancellationRequested();
        File.Move(marker, active, overwrite: true);
        return ffmpeg;
    }

    internal static async Task ExtractFfmpegAsync(string zip, string destination, CancellationToken token)
    {
        var validator = new SafePathValidator();
        using var archive = ZipFile.OpenRead(zip);
        var names = new[] { "ffmpeg.exe", "ffprobe.exe" };
        var binaries = archive.Entries.Where(entry =>
        {
            var parts = entry.FullName.Split('/');
            return parts.Length == 3 && parts[0].StartsWith("ffmpeg-", StringComparison.Ordinal) &&
                parts[1] == "bin" && names.Contains(parts[2], StringComparer.Ordinal);
        }).ToArray();
        if (binaries.Length != 2 || binaries.Select(entry => entry.Name).Distinct().Count() != 2 ||
            binaries.Select(entry => entry.FullName.Split('/')[0]).Distinct().Count() != 1)
            throw new InvalidDataException("The FFmpeg archive does not contain the expected tool pair.");
        foreach (var entry in binaries)
        {
            token.ThrowIfCancellationRequested();
            foreach (var part in entry.FullName.Split('/')) SafePathValidator.FileName(part);
            if (entry.Length is <= 0 or > 400 * 1024 * 1024 ||
                (entry.ExternalAttributes >> 16 & 0xf000) == 0xa000 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The FFmpeg archive contains an invalid binary entry.");
            await using var input = entry.Open();
            await using var output = new FileStream(validator.Destination(destination, entry.Name), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
            await input.CopyToAsync(output, token).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
        }
    }

    private async Task<string> GetYtDlpReleaseAsync(CancellationToken token)
    {
        using var json = JsonDocument.Parse(await ReadTextAsync(
            new Uri("https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest"), token).ConfigureAwait(false));
        var tag = json.RootElement.GetProperty("tag_name").GetString();
        if (tag is null || tag.Length is < 8 or > 32 || tag[0] == '.' || tag.Any(ch => !char.IsAsciiDigit(ch) && ch != '.') ||
            tag.Contains("..", StringComparison.Ordinal))
            throw new IOException("GitHub returned an invalid yt-dlp release tag.");
        return tag;
    }

    internal static string ParseChecksum(string content, string? name)
    {
        foreach (var line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || parts[0].Length != 64 || !parts[0].All(Uri.IsHexDigit)) continue;
            if (name is null || (parts.Length == 2 && parts[1].TrimStart('*') == name))
                return parts[0].ToUpperInvariant();
        }
        throw new InvalidDataException("The publisher did not provide the expected SHA-256 checksum.");
    }

    internal static string ParseDenoChecksum(string content, string asset)
    {
        // Deno's Windows release workflow publishes PowerShell Get-FileHash output.
        var fields = content.TrimStart('\uFEFF').Split('\n')
            .Select(line => line.Split(':', 2, StringSplitOptions.TrimEntries))
            .Where(parts => parts.Length == 2 && parts[0] is "Algorithm" or "Hash" or "Path")
            .ToLookup(parts => parts[0], parts => parts[1], StringComparer.Ordinal);
        if (fields.Count == 0)
            return ParseChecksum(content.TrimStart('\uFEFF'), asset);
        if (fields["Algorithm"].SequenceEqual(["SHA256"], StringComparer.OrdinalIgnoreCase) &&
            fields["Hash"].ToArray() is [{ Length: 64 } hash] && hash.All(Uri.IsHexDigit) &&
            fields["Path"].ToArray() is [var path] &&
            string.Equals(Path.GetFileName(path.Replace('\\', '/')), asset, StringComparison.Ordinal))
            return hash.ToUpperInvariant();

        throw new InvalidDataException("Deno did not provide a valid SHA-256 checksum for the selected Windows archive.");
    }

    private async Task DownloadAsync(Uri url, string path, string expected, IProgress<double>? progress, CancellationToken token)
    {
        using var response = await SendAsync(url, token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                         128 * 1024, FileOptions.Asynchronous))
        {
            await CopyAsync(stream, output, 400 * 1024 * 1024, response.Content.Headers.ContentLength, progress, token)
                .ConfigureAwait(false);
            output.Flush(flushToDisk: true);
        }
        if (!await MatchesAsync(path, expected, token).ConfigureAwait(false))
            throw new InvalidDataException("The downloaded tool did not match the publisher's SHA-256 checksum.");
        progress?.Report(98);
    }

    private async Task<string> ReadTextAsync(Uri url, CancellationToken token)
    {
        using var response = await SendAsync(url, token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        await CopyAsync(stream, buffer, 2 * 1024 * 1024, response.Content.Headers.ContentLength, null, token).ConfigureAwait(false);
        return Encoding.UTF8.GetString(buffer.ToArray()).TrimStart('\uFEFF');
    }

    private async Task<HttpResponseMessage> SendAsync(Uri url, CancellationToken token)
    {
        for (var redirect = 0; redirect < 8; redirect++)
        {
            if (url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
                url.IdnHost is not ("github.com" or "api.github.com" or "release-assets.githubusercontent.com"
                    or "objects.githubusercontent.com" or "www.gyan.dev" or "gyan.dev"))
                throw new IOException("The tool publisher redirected to an unexpected address.");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("ZakDownloader/1.0");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            HttpResponseMessage response;
            try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("The tool publisher did not send a response in time.");
            }
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } next)
            {
                response.Dispose();
                url = new Uri(url, next);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.OK) return response;
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new IOException($"The tool publisher returned HTTP {status}.");
        }
        throw new IOException("The tool publisher returned too many redirects.");
    }

    private static async Task CopyAsync(Stream input, Stream output, long maximum, long? length,
        IProgress<double>? progress, CancellationToken token)
    {
        if (length > maximum) throw new InvalidDataException("The tool download exceeds its size limit.");
        var buffer = new byte[128 * 1024];
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        long bytes = 0;
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(30));
            int read;
            try { read = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("The tool download stopped sending data.");
            }
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
            if (read == 0) break;
            bytes += read;
            if (bytes > maximum) throw new InvalidDataException("The tool download exceeds its size limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            if (length is > 0) progress?.Report(Math.Min(95, bytes * 95d / length.Value));
        }
        if (length is { } expected && bytes != expected)
            throw new IOException("The tool download ended before its declared length.");
    }

    private static async Task<bool> MatchesAsync(string path, string checksum, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        var digest = await SHA256.HashDataAsync(file, token).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(checksum));
    }

    private string EnsureDirectory()
    {
        var root = paths.DirectoryPath(toolsDirectory);
        Directory.CreateDirectory(root);
        return paths.DirectoryPath(root);
    }

    private static string? ActiveFfmpeg(string root)
    {
        var marker = Path.Combine(root, "ffmpeg-current.txt");
        if (!File.Exists(marker)) return null;
        SafePathValidator.ValidateFile(marker);
        if (new FileInfo(marker).Length > 128) return null;
        var name = File.ReadAllText(marker).Trim();
        if (name.Length is not (71 or 104) || !name.StartsWith("ffmpeg-", StringComparison.Ordinal) ||
            !name.AsSpan(7, 64).ToString().All(Uri.IsHexDigit) ||
            (name.Length == 104 && (name[71] != '-' || !Guid.TryParseExact(name[72..], "N", out _))))
            return null;
        var release = new SafePathValidator().DirectoryPath(Path.Combine(root, name));
        foreach (var executable in new[] { "ffmpeg.exe", "ffprobe.exe" })
        {
            if (Existing(release, executable) is not { } path) return null;
            SafePathValidator.ValidateFile(path);
        }
        return Path.Combine(release, "ffmpeg.exe");
    }

    private static string? WinGetExecutable(string directory, MediaTool tool, string name)
    {
        try
        {
            if (!Directory.Exists(directory)) return null;
            var prefixes = tool switch
            {
                MediaTool.YtDlp => new[] { "yt-dlp.yt-dlp_" },
                MediaTool.Ffmpeg => new[] { "Gyan.FFmpeg", "BtbN.FFmpeg" },
                _ => new[] { "DenoLand.Deno", "OpenJS.NodeJS" }
            };
            foreach (var package in Directory.EnumerateDirectories(directory))
            {
                if (!prefixes.Any(prefix => Path.GetFileName(package).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (Existing(package, name) is { } direct) return direct;
                if (Existing(Path.Combine(package, "bin"), name) is { } bin) return bin;
                foreach (var folder in Directory.EnumerateDirectories(package, "ffmpeg*"))
                    if (Existing(Path.Combine(folder, "bin"), name) is { } nested) return nested;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static string FileName(MediaTool tool) => tool switch
    {
        MediaTool.YtDlp => "yt-dlp.exe", MediaTool.Ffmpeg => "ffmpeg.exe", MediaTool.Deno => "deno.exe",
        _ => throw new ArgumentOutOfRangeException(nameof(tool))
    };

    private static string? Existing(string directory, string name)
    {
        if (!Path.IsPathFullyQualified(directory)) return null;
        var path = Path.Combine(directory, name);
        return File.Exists(path) ? path : null;
    }
}
