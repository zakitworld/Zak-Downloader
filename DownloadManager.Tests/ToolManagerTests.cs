using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using DownloadManager.Core;
using Xunit;

namespace DownloadManager.Tests;

public sealed class ToolManagerTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private string Tools => Path.Combine(root, "Tools");

    [Fact]
    public async Task ResolvesConfiguredBeforeManagedAndIgnoresStaleConfiguration()
    {
        using var http = Stub(_ => throw new InvalidOperationException());
        var manager = new ToolManagerService(http, Tools);
        var configured = Path.Combine(root, "custom.exe");
        var managed = Path.Combine(Directory.CreateDirectory(Tools).FullName, "yt-dlp.exe");
        await File.WriteAllTextAsync(configured, "configured");
        await File.WriteAllTextAsync(managed, "managed");
        Assert.Equal(configured, manager.FindExecutable(MediaTool.YtDlp, configured));
        Assert.Equal(managed, manager.FindExecutable(MediaTool.YtDlp, Path.Combine(root, "missing.exe")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InstallsOnlyVerifiedYtDlpAndPreservesExistingBinaryOnMismatch(bool valid)
    {
        var payload = "verified fixture"u8.ToArray();
        var sha = Convert.ToHexString(SHA256.HashData(payload));
        using var http = Stub(path => path switch
        {
            "/repos/yt-dlp/yt-dlp/releases/latest" => new StringContent("""{"tag_name":"2026.11.23"}"""),
            "/yt-dlp/yt-dlp/releases/download/2026.11.23/SHA2-256SUMS" =>
                new StringContent($"{(valid ? sha : new string('0', 64))}  yt-dlp.exe\n"),
            "/yt-dlp/yt-dlp/releases/download/2026.11.23/yt-dlp.exe" => new ByteArrayContent(payload),
            _ => throw new InvalidOperationException(path)
        });
        var manager = new ToolManagerService(http, Tools);
        var existing = Path.Combine(Directory.CreateDirectory(Tools).FullName, "yt-dlp.exe");
        await File.WriteAllTextAsync(existing, "previous");
        var progress = new ProgressCapture();
        if (valid)
        {
            Assert.Equal(existing, await manager.InstallAsync(MediaTool.YtDlp, progress));
            Assert.Equal(payload, await File.ReadAllBytesAsync(existing));
            Assert.Equal(100, progress.Values[^1]);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => manager.InstallAsync(MediaTool.YtDlp, progress));
            Assert.Equal("previous", await File.ReadAllTextAsync(existing));
            Assert.DoesNotContain(100, progress.Values);
        }
        Assert.Empty(Directory.EnumerateDirectories(Tools, ".install-*"));
    }

    [Fact]
    public async Task ActivatesVerifiedFfmpegPairAndSkipsUnrelatedZipEntries()
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in new[] { "ffmpeg-9.1-essentials_build/bin/ffmpeg.exe",
                "ffmpeg-9.1-essentials_build/bin/ffprobe.exe", "../outside.exe" })
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write("fixture"u8);
            }
        }
        var payload = bytes.ToArray();
        var sha = Convert.ToHexString(SHA256.HashData(payload));
        var archiveReads = 0;
        using var http = Stub(path =>
        {
            if (path.EndsWith(".sha256", StringComparison.Ordinal)) return new StringContent(sha);
            if (path.EndsWith(".zip.ver", StringComparison.Ordinal)) return new StringContent("9.1\n");
            archiveReads++;
            return new ByteArrayContent(payload);
        });
        var manager = new ToolManagerService(http, Tools);
        Assert.Equal("9.1", await manager.GetLatestVersionAsync(MediaTool.Ffmpeg));
        var ffmpeg = await manager.InstallAsync(MediaTool.Ffmpeg);
        Assert.Equal(ffmpeg, manager.FindExecutable(MediaTool.Ffmpeg));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe")));
        Assert.Empty(Directory.EnumerateFiles(Tools, "outside.exe", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(Tools, "*.zip", SearchOption.AllDirectories));
        Assert.Equal(ffmpeg, await manager.InstallAsync(MediaTool.Ffmpeg));
        Assert.Equal(1, archiveReads);
    }

    [Fact]
    public async Task RejectsExecutableDownloadsRedirectedOutsidePublisherHosts()
    {
        using var http = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://untrusted.example/anything") }
        }));
        var manager = new ToolManagerService(http, Tools);
        await Assert.ThrowsAsync<IOException>(() => manager.GetLatestVersionAsync(MediaTool.YtDlp));
    }

    private static HttpClient Stub(Func<string, HttpContent> respond) => new(new Handler(uri =>
        new HttpResponseMessage(HttpStatusCode.OK) { Content = respond(uri.AbsolutePath) }));

    private sealed class Handler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(request.RequestUri!));
    }

    private sealed class ProgressCapture : IProgress<double>
    {
        public List<double> Values { get; } = [];
        public void Report(double value) => Values.Add(value);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
