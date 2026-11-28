using System.IO.Compression;
using System.Diagnostics;
using System.Net;
using DownloadManager.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DownloadManager.Tests;

public sealed class MediaAndBatchTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private readonly string folder = Directory.CreateTempSubdirectory().FullName;

    [Fact]
    public void ParsesMediaMetadataAndProgress()
    {
        var media = YtDlpService.ParseMetadata("""
            {
              "title": "Example clip",
              "duration": 72.5,
              "thumbnail": "https://example.net/cover.jpg",
              "formats": [
                {"format_id":"137","width":1920,"height":1080,"fps":60,"vcodec":"avc1","acodec":"none","ext":"mp4","filesize":15000000},
                {"format_id":"140","vcodec":"none","acodec":"mp4a.40.2","ext":"m4a","filesize_approx":300000}
              ]
            }
            """);
        Assert.Equal("Example clip", media.Title);
        Assert.Equal(72.5, media.Duration);
        Assert.Equal("https://example.net/cover.jpg", media.Thumbnail?.AbsoluteUri);
        Assert.Collection(media.Formats, video =>
        {
            Assert.Equal("137", video.Id);
            Assert.Equal("1920×1080", video.Resolution);
            Assert.Equal(1080, video.Height);
            Assert.Equal(60, video.Fps);
            Assert.Equal("avc1", video.VideoCodec);
            Assert.Equal("none", video.AudioCodec);
            Assert.Equal("mp4", video.Extension);
            Assert.Equal(15_000_000, video.Bytes);
        }, audio =>
        {
            Assert.Equal("mp4a.40.2", audio.AudioCodec);
            Assert.Equal(300_000, audio.Bytes);
        });
        var progress = Assert.IsType<MediaProgress>(YtDlpService.ParseProgress("zak-progress| 42.5%|2500000.5|18|4000000"));
        Assert.Equal(42.5, progress.Percent);
        Assert.Equal(2500000.5, progress.BytesPerSecond);
        Assert.Equal(TimeSpan.FromSeconds(18), progress.Eta);
        Assert.Equal(4_000_000, progress.Downloaded);
        Assert.Null(YtDlpService.ParseProgress("zak-progress|NA|NA|NA|NA")!.Eta);
        Assert.Null(YtDlpService.ParseProgress("[Merger] irrelevant"));
    }

    [Fact]
    public async Task CancellingTheMediaCommandStopsItsChildProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        const string script = """
            $ErrorActionPreference = 'Stop'
            $child = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -WindowStyle Hidden -PassThru -ArgumentList '-NoProfile', '-NonInteractive', '-Command', 'Start-Sleep -Seconds 40'
            [Console]::WriteLine($child.Id)
            $child.WaitForExit()
            """;
        using var cancel = new CancellationTokenSource();
        var childId = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = YtDlpService.ExecuteAsync(powershell, ["-NoProfile", "-NonInteractive", "-Command", script],
            line => { if (int.TryParse(line, out var id)) childId.TrySetResult(id); }, folder, cancel.Token);
        Process? child = null;
        try
        {
            child = Process.GetProcessById(await childId.Task.WaitAsync(Deadline));
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Deadline));
            await child.WaitForExitAsync().WaitAsync(Deadline);
        }
        finally
        {
            await cancel.CancelAsync();
            if (child is { HasExited: false }) child.Kill(entireProcessTree: true);
            child?.Dispose();
            try { await run.WaitAsync(Deadline); }
            catch (OperationCanceledException) { }
        }
    }

    [Theory]
    [InlineData("[001-010]", "001", "010", 10)]
    [InlineData("[a-d]", "a", "d", 4)]
    [InlineData("[A-D]", "A", "D", 4)]
    public void ExpandsPaddedAndLetterRanges(string range, string first, string last, int count)
    {
        var list = BatchUrlGenerator.Expand($"https://files.example/item_{range}.zip");
        Assert.Equal(count, list.Count);
        Assert.Equal($"/item_{first}.zip", list[0].AbsolutePath);
        Assert.Equal($"/item_{last}.zip", list[^1].AbsolutePath);
    }

    [Theory]
    [InlineData("[0001-1001]")]
    [InlineData("[10-1]")]
    [InlineData("[1-z]")]
    [InlineData("[a-Z]")]
    [InlineData("[01-03][a-b]")]
    [InlineData("[1-]")]
    public void RejectsInvalidOrExcessiveRanges(string pattern) =>
        Assert.Throws<ArgumentException>(() => BatchUrlGenerator.Expand($"https://files.example/{pattern}.zip"));

    [Fact]
    public async Task ExtractsValidatedZipAndDeletesSourceOnlyAfterSuccess()
    {
        var zip = CreateZip("bundle.zip", ("nested/info.txt", "safe"), ("plain.txt", "hello"));
        var output = await new ArchiveExtractorService().ExtractAsync(zip, deleteAfterSuccess: true);
        Assert.Equal(Path.Combine(folder, "bundle"), output);
        Assert.Equal("safe", await File.ReadAllTextAsync(Path.Combine(output, "nested", "info.txt")));
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(output, "plain.txt")));
        Assert.False(File.Exists(zip));
    }

    [Theory]
    [InlineData("../../evil.dll")]
    [InlineData("..\\..\\evil.dll")]
    [InlineData("/absolute.txt")]
    [InlineData("nested/NUL.txt")]
    public async Task RejectsUnsafeZipEntriesWithoutPublishingOutputOrDeletingArchive(string entry)
    {
        var zip = CreateZip("bad.zip", ("first.txt", "safe"), (entry, "unsafe"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new ArchiveExtractorService().ExtractAsync(zip, deleteAfterSuccess: true));
        Assert.False(Directory.Exists(Path.Combine(folder, "bad")));
        Assert.True(File.Exists(zip));
        Assert.Empty(Directory.EnumerateDirectories(folder));
    }

    [Fact]
    public async Task DuplicatePoliciesRecognizeNormalizedUrlsAndStageOverwriteUntilComplete()
    {
        var payload = "old"u8.ToArray();
        using var client = new HttpClient(new Server(() => Volatile.Read(ref payload)));
        await using var engine = new DownloadEngine(client, Path.Combine(folder, "jobs.db"));
        var url = new Uri("https://example.com/file.zip#one");
        var original = await engine.AddAsync(new(url, folder));
        async Task<DownloadState> Finish(Guid id)
        {
            var complete = new TaskCompletionSource<DownloadState>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Observe(DownloadProgress progress)
            {
                if (progress.State.Id == id && progress.State.Status is DownloadStatus.Completed or DownloadStatus.Failed)
                    complete.TrySetResult(progress.State);
            }
            engine.ProgressChanged += Observe;
            try
            {
                await engine.ResumeAsync(id);
                return await complete.Task.WaitAsync(Deadline);
            }
            finally { engine.ProgressChanged -= Observe; }
        }
        Assert.Equal(DownloadStatus.Completed, (await Finish(original.Id)).Status);
        var duplicate = await Assert.ThrowsAsync<DuplicateDownloadException>(() =>
            engine.AddAsync(new(new Uri("https://EXAMPLE.com:443/file.zip#two"), folder)));
        Assert.Equal(original.Id, duplicate.Existing.Id);
        Assert.True(duplicate.CanOverwrite);
        var filenameDuplicate = await Assert.ThrowsAsync<DuplicateDownloadException>(() =>
            engine.AddAsync(new(new Uri("https://mirror.example/file.zip"), folder)));
        Assert.Equal(original.Id, filenameDuplicate.Existing.Id);

        Volatile.Write(ref payload, "new"u8.ToArray());
        var replacement = await engine.AddAsync(new(url, folder, DuplicatePolicy: DuplicatePolicy.Overwrite,
            ExpectedDuplicateId: original.Id));
        Assert.Equal(original.Path, replacement.Path);
        Assert.Equal("old", await File.ReadAllTextAsync(original.Path));
        var result = await Finish(replacement.Id);
        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal("new", await File.ReadAllTextAsync(result.Path));
        Assert.Contains(await engine.LoadAsync(), row => row.State.Id == original.Id && row.State.Status == DownloadStatus.Superseded);
        var renamed = await engine.AddAsync(new(url, folder, DuplicatePolicy: DuplicatePolicy.Rename));
        Assert.EndsWith("file (1).zip", renamed.Path);
    }

    private string CreateZip(string name, params (string Name, string Text)[] entries)
    {
        var path = Path.Combine(folder, name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var entry in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(entry.Name).Open());
            writer.Write(entry.Text);
        }
        return path;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(folder, recursive: true);
    }

    private sealed class Server(Func<byte[]> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body()) });
    }
}
