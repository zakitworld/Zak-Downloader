using System.Globalization;
using System.Diagnostics;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CliWrap;

namespace DownloadManager.Core;

public enum MediaOutput { Mp4, M4a, Mp3 }
public sealed record MediaSelection(string Selector, MediaOutput Output, string? Title = null, long? EstimatedBytes = null);
public sealed record MediaFormat(string Id, string Resolution, int? Height, double? Fps,
    string? VideoCodec, string? AudioCodec, string? Extension, long? Bytes);
public sealed record MediaMetadata(string Title, double? Duration, Uri? Thumbnail, MediaFormat[] Formats);
public sealed record MediaProgress(double? Percent, double? BytesPerSecond, TimeSpan? Eta, long? Downloaded);
public sealed record DependencyStatus(string? Path, string? Version, string? Error);

public sealed class YtDlpService
{
    internal const string Mp4Fallback = "bv*[ext=mp4]+ba[ext=m4a]/b[ext=mp4]/bv*+ba/b";
    public string? ConfiguredPath { get; set; }
    public YtDlpBrowserCookies BrowserCookies { get; set; }
    internal string? FfmpegPath { get; set; }

    public static bool IsKnownMediaPage(Uri url)
    {
        if (url.Scheme is not ("http" or "https") || AdaptiveManifest.Matches(url) ||
            Path.GetExtension(url.AbsolutePath).ToLowerInvariant() is ".mp4" or ".m4a" or ".mp3" or ".webm") return false;
        var host = url.IdnHost.TrimEnd('.');
        return new[] { "youtube.com", "youtu.be", "youtube-nocookie.com", "vimeo.com", "dailymotion.com", "twitch.tv" }
            .Any(domain => host == domain || host.EndsWith("." + domain, StringComparison.Ordinal));
    }

    public string FindExecutable() => ToolManagerService.Shared.FindExecutable(MediaTool.YtDlp, ConfiguredPath);

    public Task<DependencyStatus> GetStatusAsync(CancellationToken token = default) =>
        ReadVersionAsync(FindExecutable, ["--ignore-config", "--version"], token);

    public static bool IsYouTube(Uri url)
    {
        var host = url.IdnHost.TrimEnd('.');
        return host is "youtu.be" or "youtube.com" or "youtube-nocookie.com" ||
            host.EndsWith(".youtube.com", StringComparison.Ordinal) ||
            host.EndsWith(".youtube-nocookie.com", StringComparison.Ordinal);
    }

    internal static Uri SingleVideoUrl(Uri url)
    {
        if (!IsYouTube(url) || url.Query.Length == 0 || url.AbsolutePath.Equals("/playlist", StringComparison.OrdinalIgnoreCase))
            return url;
        var parts = url.Query[1..].Split('&').Where(part =>
            Uri.UnescapeDataString(part.Split('=', 2)[0]).ToLowerInvariant() is not ("list" or "index" or "start_radio"));
        return new UriBuilder(url) { Query = string.Join("&", parts) }.Uri;
    }

    internal static string EffectiveSelector(MediaSelection selection) => selection.Output switch
    {
        MediaOutput.Mp4 when selection.Selector is "bv*+ba/b" or Mp4Fallback => Mp4Fallback,
        MediaOutput.Mp4 => selection.Selector + "/" + Mp4Fallback,
        MediaOutput.M4a when selection.Selector == "bestaudio/best" => "bestaudio[ext=m4a]/bestaudio/best",
        _ => selection.Selector
    };

    public static Task<DependencyStatus> GetFfmpegStatusAsync(string? path, CancellationToken token = default) =>
        ReadVersionAsync(new FfmpegMuxerService { ConfiguredPath = path }.FindExecutable, ["-version"], token);

    public static async Task<DependencyStatus> GetRuntimeStatusAsync(CancellationToken token = default)
    {
        var runtime = ToolManagerService.Shared.FindJavaScriptRuntimes().FirstOrDefault();
        if (runtime.Path is null) return new(null, null, "Deno or Node.js was not found.");
        var status = await ReadVersionAsync(() => runtime.Path, ["--version"], token).ConfigureAwait(false);
        return status with { Version = status.Version is { } version && runtime.Runtime == "node"
            ? "Node.js " + version : status.Version };
    }

    private static async Task<DependencyStatus> ReadVersionAsync(Func<string> locate, string[] arguments, CancellationToken token)
    {
        string? path = null;
        try
        {
            path = locate();
            string? version = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            await ExecuteAsync(path, arguments, line => version ??= line, null, timeout.Token).ConfigureAwait(false);
            return new(path, version, null);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            return new(path, null, ex is OperationCanceledException ? "Version check timed out." : ex.Message);
        }
    }

    public async Task<MediaMetadata> ProbeAsync(Uri url, DownloadHeaders? headers = null, CancellationToken token = default)
    {
        ValidateUrl(url);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var result = new StringBuilder();
        try
        {
            await RunAsync(url, headers, ["--dump-single-json", "--skip-download"], line =>
            {
                if (result.Length + line.Length > 16 * 1024 * 1024)
                    throw new InvalidDataException("yt-dlp metadata exceeds the supported size.");
                result.AppendLine(line);
            }, timeout.Token, resetOutput: () => result.Clear()).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("yt-dlp did not return media formats in time.");
        }
        return ParseMetadata(result.ToString());
    }

    internal static void ValidateSelection(MediaSelection selection)
    {
        if (!Enum.IsDefined(selection.Output) || selection.Selector.Length is < 1 or > 128 ||
            !Regex.IsMatch(selection.Selector, @"\A[A-Za-z0-9_.*+/\-]+\z", RegexOptions.CultureInvariant))
            throw new ArgumentException("Choose a supported yt-dlp format.");
    }

    internal static string Extension(MediaOutput output) => output.ToString().ToLowerInvariant();

    internal async Task<string> DownloadAsync(DownloadState state, DownloadHeaders? headers, long limit,
        Action<MediaProgress> report, CancellationToken token)
    {
        var selection = state.Media ?? throw new InvalidOperationException("No media format was selected.");
        ValidateSelection(selection);
        var paths = new SafePathValidator();
        var workspace = Workspace(state.Id);
        Directory.CreateDirectory(workspace);
        paths.DirectoryPath(workspace);
        var ext = Extension(selection.Output);
        var output = paths.Destination(workspace, "media." + ext);
        foreach (var item in Directory.EnumerateFileSystemEntries(workspace))
            SafePathValidator.ValidateFile(item);
        var ffmpeg = new FfmpegMuxerService { ConfiguredPath = FfmpegPath }.FindExecutable();
        var arguments = new List<string>
        {
            "--continue", "--part", "--no-overwrites", "--newline", "--progress",
            "--progress-template", "download:zak-progress|%(progress._percent_str)s|%(progress.speed)s|%(progress.eta)s|%(progress.downloaded_bytes)s",
            "--output", workspace.Replace("%", "%%") + Path.DirectorySeparatorChar + "media.%(ext)s",
            "--ffmpeg-location", ffmpeg,
            "--format", EffectiveSelector(selection)
        };
        if (selection.Output == MediaOutput.Mp4)
            arguments.AddRange(["--merge-output-format", "mp4", "--remux-video", "mp4"]);
        else
            arguments.AddRange(["--extract-audio", "--audio-format", ext]);
        if (limit > 0) arguments.AddRange(["--limit-rate", limit.ToString(CultureInfo.InvariantCulture)]);
        await RunAsync(state.Url, headers, arguments, line =>
        {
            if (ParseProgress(line) is { } progress) report(progress);
        }, token, workspace).ConfigureAwait(false);
        SafePathValidator.ValidateFile(output);
        if (!File.Exists(output) || new FileInfo(output).Length == 0)
            throw new IOException("yt-dlp did not produce the selected media file.");
        return output;
    }

    private async Task RunAsync(Uri url, DownloadHeaders? headers, IEnumerable<string> arguments,
        Action<string> output, CancellationToken token, string? workspace = null, Action? resetOutput = null)
    {
        ValidateUrl(url);
        var executable = FindExecutable();
        var youtube = IsYouTube(url);
        url = SingleVideoUrl(url);
        var args = new List<string> { "--ignore-config", "--no-plugin-dirs", "--no-playlist", "--playlist-items", "1",
            "--no-colors", "--encoding", "utf-8",
            "--no-cache-dir", "--socket-timeout", "30" };
        if (youtube)
        {
            var runtimes = ToolManagerService.Shared.FindJavaScriptRuntimes().ToArray();
            if (runtimes.Length == 0) throw new ToolNotFoundException(MediaTool.Deno);
            args.Add("--no-js-runtimes");
            foreach (var runtime in runtimes)
                args.AddRange(["--js-runtimes", $"{runtime.Runtime}:{runtime.Path}"]);
        }
        string? cookieFile = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(headers?.UserAgent) && !headers.UserAgent.Any(char.IsControl))
                args.AddRange(["--user-agent", headers.UserAgent]);
            if (url.Scheme == "https" && headers?.Cookies is { Length: > 0 } cookies)
            {
                var version = await GetStatusAsync(token).ConfigureAwait(false);
                if (!DateOnly.TryParseExact(version.Version?.Trim().Split(' ')[0], "yyyy.MM.dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var release) || release < new DateOnly(2023, 7, 6))
                    throw new IOException("Update yt-dlp before forwarding browser cookies.");
                var root = new SafePathValidator().DirectoryPath(workspace ?? Path.GetTempPath());
                cookieFile = new SafePathValidator().Destination(root, "zak-cookies-" + Guid.NewGuid().ToString("N") + ".txt");
                await using (var file = new FileStream(cookieFile, FileMode.CreateNew, FileAccess.Write))
                await using (var writer = new StreamWriter(file))
                {
                    await writer.WriteLineAsync("# Netscape HTTP Cookie File").ConfigureAwait(false);
                    var expires = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
                    foreach (var cookie in cookies.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    {
                        var separator = cookie.IndexOf('=');
                        if (separator <= 0 || cookie.Any(char.IsControl)) continue;
                        await writer.WriteLineAsync($"{url.IdnHost}\tFALSE\t/\tTRUE\t{expires}\t{cookie[..separator]}\t{cookie[(separator + 1)..]}")
                            .ConfigureAwait(false);
                    }
                }
                args.AddRange(["--cookies", cookieFile]);
            }
            args.AddRange(arguments);
            args.AddRange(["--", url.AbsoluteUri]);
            await ExecuteWithCookieFallbackAsync(args, youtube && url.Scheme == "https" ? BrowserCookies : YtDlpBrowserCookies.None,
                attempt => ExecuteAsync(executable, attempt, output, workspace, token), resetOutput, token).ConfigureAwait(false);
        }
        finally { if (cookieFile is not null) File.Delete(cookieFile); }
    }

    internal static async Task ExecuteWithCookieFallbackAsync(IReadOnlyList<string> args, YtDlpBrowserCookies browser,
        Func<IReadOnlyList<string>, Task> execute, Action? resetOutput, CancellationToken token)
    {
        var browserName = browser switch
        {
            YtDlpBrowserCookies.Edge => "edge", YtDlpBrowserCookies.Chrome => "chrome",
            YtDlpBrowserCookies.Brave => "brave", YtDlpBrowserCookies.Firefox => "firefox", _ => null
        };
        try { await execute(args).ConfigureAwait(false); }
        catch (YtDlpCommandException first) when (browserName is not null && first.AuthenticationChallenge)
        {
            token.ThrowIfCancellationRequested();
            resetOutput?.Invoke();
            var retry = new List<string> { "--cookies-from-browser", browserName };
            for (var i = 0; i < args.Count; i++)
            {
                if (args[i] == "--cookies") { i++; continue; }
                retry.Add(args[i]);
            }
            try { await execute(retry).ConfigureAwait(false); }
            catch (YtDlpCommandException failed) { throw failed.WithPrevious(first); }
        }
    }

    internal static async Task ExecuteAsync(string executable, IEnumerable<string> arguments, Action<string> output,
        string? workspace, CancellationToken token)
    {
        var args = arguments.ToArray();
        const int limit = 256 * 1024;
        var diagnostics = new Queue<string>();
        var chars = 0;
        var truncated = false;
        var command = Cli.Wrap(executable).WithArguments(args).WithValidation(CommandResultValidation.None)
            .WithStandardOutputPipe(PipeTarget.ToDelegate(output))
            .WithStandardErrorPipe(PipeTarget.ToDelegate(line =>
            {
                if (line.Length >= limit)
                {
                    line = line[..(limit - 1)];
                    truncated = true;
                }
                while (chars + line.Length + 1 > limit && diagnostics.TryDequeue(out var discarded))
                {
                    chars -= discarded.Length + 1;
                    truncated = true;
                }
                diagnostics.Enqueue(line);
                chars += line.Length + 1;
            }));
        if (workspace is not null) command = command.WithWorkingDirectory(workspace);
        token.ThrowIfCancellationRequested();
        using var terminate = new CancellationTokenSource();
        var execution = command.ExecuteAsync(terminate.Token);
        Process? process = null;
        try { process = Process.GetProcessById(execution.ProcessId); }
        catch (ArgumentException) { }
        using (process)
        {
            using var cancel = token.Register(() =>
            {
                try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
                finally { terminate.Cancel(); }
            });
            var result = await execution.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (result.ExitCode != 0)
            {
                var stderr = string.Join("\n", diagnostics);
                for (var i = 0; i + 1 < args.Length; i++)
                    if (args[i] == "--cookies") stderr = stderr.Replace(args[i + 1], "<temporary cookie file>", StringComparison.OrdinalIgnoreCase);
                throw new YtDlpCommandException(executable, args, result.ExitCode,
                    (truncated ? "[Earlier output truncated]\n" : "") + stderr);
            }
        }
    }

    internal static string Workspace(Guid id) =>
        new SafePathValidator().DirectoryPath(Path.Combine(Path.GetTempPath(), "ZakMedia", id.ToString("N")));

    internal static void Cleanup(Guid id)
    {
        var directory = Workspace(id);
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private static void ValidateUrl(Uri url) => BatchUrlGenerator.ParseUrl(url.AbsoluteUri);

    public static MediaMetadata ParseMetadata(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (Text(root, "_type") is "playlist" or "multi_video")
            throw new InvalidDataException("Select a single media page.");
        var formats = new List<MediaFormat>();
        if (root.TryGetProperty("formats", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (Text(item, "format_id") is not { Length: > 0 } id) continue;
                if (item.TryGetProperty("has_drm", out var drm) && drm.ValueKind == JsonValueKind.True) continue;
                var height = Number(item, "height");
                var width = Number(item, "width");
                var resolution = Text(item, "resolution") ?? (height is > 0
                    ? width is > 0 ? $"{width:0}×{height:0}" : $"{height:0}p" : "Audio");
                var size = Number(item, "filesize") ?? Number(item, "filesize_approx");
                formats.Add(new(id, resolution, height is > 0 and <= int.MaxValue ? (int)height.Value : null,
                    Number(item, "fps"), Text(item, "vcodec"), Text(item, "acodec"), Text(item, "ext"),
                    size is > 0 and < long.MaxValue ? (long)size.Value : null));
            }
        }
        var thumbnail = Uri.TryCreate(Text(root, "thumbnail"), UriKind.Absolute, out var image) &&
            image.Scheme is "http" or "https" && image.UserInfo.Length == 0 ? image : null;
        return new(Text(root, "title") ?? "Media", Number(root, "duration"), thumbnail, formats.ToArray());
    }

    public static MediaProgress? ParseProgress(string line)
    {
        var parts = line.Split('|');
        if (parts.Length != 5 || parts[0] != "zak-progress") return null;
        double? Read(string value) => double.TryParse(value.Trim().TrimEnd('%'), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) && parsed >= 0 ? parsed : null;
        var percent = Read(parts[1]);
        var eta = Read(parts[3]);
        var bytes = Read(parts[4]);
        return new(percent is null ? null : Math.Min(100, percent.Value), Read(parts[2]),
            eta is >= 0 and < 315360000 ? TimeSpan.FromSeconds(eta.Value) : null,
            bytes is >= 0 and < long.MaxValue ? (long)bytes.Value : null);
    }

    private static string? Text(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double? Number(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
}
