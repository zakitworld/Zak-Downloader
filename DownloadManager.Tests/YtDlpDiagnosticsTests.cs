using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DownloadManager.Core;
using Xunit;

namespace DownloadManager.Tests;

public sealed class YtDlpDiagnosticsTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory().FullName;

    [Fact]
    public async Task CapturesRealStderrSeparatelyFromStdout()
    {
        if (!OperatingSystem.IsWindows()) return;
        var executable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var stdout = new List<string>();
        var failure = await Assert.ThrowsAsync<YtDlpCommandException>(() =>
            YtDlpService.ExecuteAsync(executable, ["-NoProfile", "-NonInteractive", "-Command",
                """[Console]::WriteLine('{"title":"test"}'); [Console]::Error.WriteLine('WARNING: fixture'); [Console]::Error.WriteLine('ERROR: Requested format is not available'); exit 1"""],
                stdout.Add, directory, CancellationToken.None));
        Assert.Equal("""{"title":"test"}""", Assert.Single(stdout));
        Assert.Equal(1, failure.ExitCode);
        Assert.Equal("Requested format is not available", failure.Message);
        Assert.Contains("WARNING: fixture", failure.TechnicalDetails);
        Assert.Contains("stderr:", failure.TechnicalDetails);
    }

    [Fact]
    public void StripsAnsiAndRedactsCredentialsInCopyableDetails()
    {
        var failure = new YtDlpCommandException("yt-dlp.exe",
            ["--cookie-test", "--cookies", "C:\\private.tmp", "--", "https://www.youtube.com/watch?v=private-url"],
            1, "\x1b[31mERROR:\x1b[0m [youtube] Sign in to confirm you're not a bot\n" +
            "WARNING: Cookie: private-cookie\nAuthorization: Bearer private-bearer");
        Assert.True(failure.AuthenticationChallenge);
        Assert.Contains("Sign in to confirm", failure.Message);
        Assert.DoesNotContain("\x1b", failure.TechnicalDetails, StringComparison.Ordinal);
        Assert.DoesNotContain("private-url", failure.TechnicalDetails);
        Assert.DoesNotContain("private-cookie", failure.TechnicalDetails);
        Assert.DoesNotContain("private-bearer", failure.TechnicalDetails);
        Assert.DoesNotContain("private.tmp", failure.TechnicalDetails);
    }

    [Theory]
    [InlineData(YtDlpBrowserCookies.None, "ERROR: HTTP Error 429", null)]
    [InlineData(YtDlpBrowserCookies.Edge, "ERROR: Requested format is not available", null)]
    [InlineData(YtDlpBrowserCookies.Edge, "ERROR: HTTP Error 429", "edge")]
    [InlineData(YtDlpBrowserCookies.Chrome, "ERROR: Sign in to confirm you're not a bot", "chrome")]
    [InlineData(YtDlpBrowserCookies.Brave, "ERROR: HTTP 403", "brave")]
    [InlineData(YtDlpBrowserCookies.Firefox, "ERROR: HTTP Error 429", "firefox")]
    public async Task RetriesOnlyOptedInAuthenticationChallenges(YtDlpBrowserCookies browser, string error, string? expected)
    {
        string[] original = ["--no-playlist", "--cookies", "forwarded.txt", "--", "https://www.youtube.com/watch?v=test"];
        var attempts = new List<IReadOnlyList<string>>();
        var resets = 0;
        var failure = await Assert.ThrowsAsync<YtDlpCommandException>(() =>
            YtDlpService.ExecuteWithCookieFallbackAsync(original, browser, args =>
            {
                attempts.Add(args);
                throw new YtDlpCommandException("yt-dlp.exe", args, 1, error);
            }, () => resets++, CancellationToken.None));
        Assert.Equal(original, attempts[0]);
        Assert.Equal(expected is null ? 1 : 2, attempts.Count);
        Assert.Equal(expected is null ? 0 : 1, resets);
        if (expected is not null)
        {
            Assert.Equal("--cookies-from-browser", attempts[1][0]);
            Assert.Equal(expected, attempts[1][1]);
            Assert.DoesNotContain("--cookies", attempts[1]);
            Assert.Contains("Browser-cookie retry:", failure.TechnicalDetails);
        }
    }

    [Fact]
    public void DropsPlaylistContextAndKeepsThePreferredFormatBeforeFallbacks()
    {
        Assert.Equal("https://www.youtube.com/watch?v=test&t=30",
            YtDlpService.SingleVideoUrl(new("https://www.youtube.com/watch?v=test&list=private&index=2&t=30")).AbsoluteUri);
        Assert.StartsWith("137+bestaudio/", YtDlpService.EffectiveSelector(new("137+bestaudio", MediaOutput.Mp4)));
        Assert.EndsWith("/bv*+ba/b", YtDlpService.EffectiveSelector(new("bv*+ba/b", MediaOutput.Mp4)));
        var failure = new YtDlpCommandException("yt-dlp.exe", [], 1,
            "WARNING: No supported JavaScript runtime could be found.\nERROR: Requested format is not available");
        Assert.True(failure.NeedsRuntime);
        Assert.Equal("Requested format is not available", failure.Message);
    }

    [Fact]
    public async Task InstallsDenoFromVerifiedArchiveAndDiscoversItAsARuntime()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var file = zip.CreateEntry("deno.exe").Open();
            file.Write("Deno fixture"u8);
        }
        var payload = buffer.ToArray();
        var sha = Convert.ToHexString(SHA256.HashData(payload));
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "aarch64" : "x86_64";
        var asset = $"deno-{arch}-pc-windows-msvc.zip";
        using var client = new HttpClient(new Publisher(path => path switch
        {
            "/repos/denoland/deno/releases/latest" => new StringContent("""{"tag_name":"v2.6.4"}"""),
            var checksum when checksum == "/denoland/deno/releases/download/v2.6.4/" + asset + ".sha256sum" =>
                new StringContent($"\r\nAlgorithm : SHA256\r\nHash      : {sha}\r\nPath      : C:\\a\\deno\\deno\\target\\release\\{asset}\r\n"),
            var download when download == "/denoland/deno/releases/download/v2.6.4/" + asset => new ByteArrayContent(payload),
            _ => throw new InvalidOperationException(path)
        }));
        var manager = new ToolManagerService(client, directory);
        var installed = await manager.InstallAsync(MediaTool.Deno);
        Assert.Equal(Path.Combine(directory, "deno.exe"), installed);
        Assert.Contains(("deno", installed), manager.FindJavaScriptRuntimes());
        Assert.Empty(Directory.EnumerateDirectories(directory));
    }

    [Theory]
    [InlineData("SHA512", "deno-x86_64-pc-windows-msvc.zip")]
    [InlineData("SHA256", "deno-aarch64-pc-windows-msvc.zip")]
    public void RejectsDenoChecksumForTheWrongAlgorithmOrArchive(string algorithm, string filename)
    {
        var report = $"Algorithm : {algorithm}\nHash : {new string('a', 64)}\nPath : C:\\release\\{filename}";
        Assert.Throws<InvalidDataException>(() =>
            ToolManagerService.ParseDenoChecksum(report, "deno-x86_64-pc-windows-msvc.zip"));
    }

    private sealed class Publisher(Func<string, HttpContent> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = reply(request.RequestUri!.AbsolutePath) });
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
