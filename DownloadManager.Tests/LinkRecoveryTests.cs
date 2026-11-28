using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DownloadManager.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DownloadManager.Tests;

public sealed class LinkRecoveryTests : IDisposable
{
    private static readonly Uri OldUrl = new("https://cdn.example/file.bin?token=old");
    private const string Fresh = "https://cdn.example/file.bin?token=fresh";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);
    private readonly string directory = Directory.CreateTempSubdirectory().FullName;
    private string Database => Path.Combine(directory, "download.db");

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task AuthenticationFailurePreservesTheSavedPartial(HttpStatusCode error)
    {
        var original = await SeedAsync();
        using var client = Client(_ => new HttpResponseMessage(error));
        await using var engine = new DownloadEngine(client, Database);
        var expired = Watch(engine, DownloadStatus.LinkExpired);
        await engine.ResumeAsync(original.Id);
        var state = await expired.WaitAsync(Deadline);
        Assert.Equal(original.Url, state.Url);
        Assert.Equal(original.ETag, state.ETag);
        Assert.Equal(original.Size, state.Size);
        Assert.Equal(original.Segments, state.Segments);
        Assert.Equal("ab......", await File.ReadAllTextAsync(original.PartialPath));
    }

    [Fact]
    public async Task FreshSourceReusesSavedOffsetsAndAtomicallyReconcilesBrowserTakeover()
    {
        var original = await SeedAsync(status: DownloadStatus.LinkExpired);
        var ranges = new ConcurrentQueue<(long?, long?)>();
        using var client = Client(request =>
        {
            Assert.Equal(Fresh, request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer fresh", request.Headers.GetValues("Authorization").Single());
            var range = request.Headers.Range?.Ranges.Single();
            if (range is not null) ranges.Enqueue((range.From, range.To));
            return Remote(request, "abcdefgh", "\"v1\"");
        });
        var takeover = Guid.NewGuid().ToString("D");
        await using (var engine = new DownloadEngine(client, Database))
        {
            await engine.RecordTakeoverAsync(takeover, DateTimeOffset.UtcNow.AddMinutes(1));
            Assert.True(await engine.ReplaceDownloadSourceAsync(original.Id, Fresh,
                new DownloadRequestHeaders(Authorization: "Bearer fresh"), resume: false, takeoverId: takeover));
            var accepted = await engine.GetTakeoverStatusAsync(takeover);
            Assert.Equal(TakeoverStatus.Accepted, accepted?.Status);
            Assert.Equal(original.Id, accepted?.DownloadId);
            Assert.Equal(original.Segments, Assert.Single(await engine.LoadAsync()).State.Segments);
            using var db = new SqliteConnection("Data Source=" + Database);
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT protected_headers FROM source_credentials";
            var protectedHeaders = Assert.IsType<byte[]>(command.ExecuteScalar());
            Assert.DoesNotContain("Bearer fresh", Encoding.UTF8.GetString(protectedHeaders));
        }

        await using var restarted = new DownloadEngine(client, Database);
        var completed = Watch(restarted, DownloadStatus.Completed);
        await restarted.ResumeAsync(original.Id);
        var state = await completed.WaitAsync(Deadline);
        Assert.Equal("abcdefgh", await File.ReadAllTextAsync(state.Path));
        Assert.Contains((0L, 1L), ranges); // Verify the old extent on the new resource.
        Assert.Contains((2L, 3L), ranges); // Start transferring from the saved offset.
        Assert.Equal(Fresh, state.Url.AbsoluteUri);
        var store = new DownloadStore(Database);
        await using (store) Assert.Empty(store.LoadSourceHeaders());
    }

    [Theory]
    [InlineData("toolongxx", "file size")]
    [InlineData("XXcdefgh", "bytes do not match")]
    public async Task RejectedReplacementLeavesTheOriginalUrlAndPartialIntact(string payload, string error)
    {
        var original = await SeedAsync(status: DownloadStatus.LinkExpired);
        using var client = Client(request => Remote(request, payload, "\"v1\""));
        await using var engine = new DownloadEngine(client, Database);
        var rejected = await Assert.ThrowsAsync<IOException>(() =>
            engine.ReplaceDownloadSourceAsync(original.Id, Fresh, new DownloadRequestHeaders()));
        Assert.Contains(error, rejected.Message);
        var state = Assert.Single(await engine.LoadAsync()).State;
        Assert.Equal(original.Url, state.Url);
        Assert.Equal(original.Segments, state.Segments);
        Assert.Equal("ab......", await File.ReadAllTextAsync(state.PartialPath));
    }

    [Fact]
    public async Task ConfirmedUnvalidatedSourceVerifiesSavedExtentsInOneFullResponse()
    {
        var original = await SeedAsync(status: DownloadStatus.LinkExpired);
        using var client = Client(_ => Body(HttpStatusCode.OK, "abcdefgh", null));
        await using var engine = new DownloadEngine(client, Database);
        await Assert.ThrowsAsync<SourceConfirmationRequiredException>(() =>
            engine.ReplaceDownloadSourceAsync(original.Id, Fresh, new DownloadRequestHeaders()));
        var completed = Watch(engine, DownloadStatus.Completed);
        Assert.True(await engine.ReplaceDownloadSourceAsync(original.Id, Fresh, new DownloadRequestHeaders(),
            confirmUnmatchedIdentity: true));
        var state = await completed.WaitAsync(Deadline);
        Assert.Equal("abcdefgh", await File.ReadAllTextAsync(state.Path));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("see https://example.com/file.zip")]
    [InlineData("file:///C:/file.mp4")]
    [InlineData("javascript:https://example.net/file.zip")]
    [InlineData("https://example.net/page?name=file.zip")]
    [InlineData("https://someone@example.net/file.zip")]
    public void ClipboardRejectsNonDownloadText(string text) => Assert.Null(new ClipboardUrlFilter().Accept(text));

    [Fact]
    public void ClipboardAcceptsDownloadUrlsAndDeduplicatesRepeatedCopies()
    {
        var filter = new ClipboardUrlFilter();
        Assert.Equal("https://example.com/video.M3U8?token=fresh",
            filter.Accept(" https://EXAMPLE.com/video.M3U8?token=fresh ")?.AbsoluteUri);
        Assert.Null(filter.Accept("https://example.com/video.M3U8?token=fresh#play"));
        Assert.NotNull(filter.Accept("https://example.com/video.M3U8?token=new"));
        Assert.NotNull(filter.Accept("http://example.com/file%2Ezip"));
    }

    private async Task<DownloadState> SeedAsync(DownloadStatus status = DownloadStatus.Paused)
    {
        using var client = Client(request => Remote(request, "abcdefgh", "\"v1\""));
        DownloadState job;
        await using (var engine = new DownloadEngine(client, Database))
            job = await engine.AddAsync(new(OldUrl, directory, SegmentCount: 2));
        job = job with
        {
            Status = status, Size = 8, ETag = "\"v1\"", SupportsRanges = true,
            ResourceKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OldUrl.AbsoluteUri))),
            Segments = [new(0, 2, 3), new(4, 4, 7)]
        };
        await File.WriteAllTextAsync(job.PartialPath, "ab......");
        using var db = new SqliteConnection("Data Source=" + Database);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE downloads SET state=$state WHERE id=$id";
        command.Parameters.AddWithValue("$id", job.Id.ToString());
        command.Parameters.AddWithValue("$state", JsonSerializer.Serialize(job));
        Assert.Equal(1, command.ExecuteNonQuery());
        return job;
    }

    private static Task<DownloadState> Watch(DownloadEngine engine, DownloadStatus status)
    {
        var found = new TaskCompletionSource<DownloadState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.ProgressChanged += progress =>
        {
            if (progress.State.Status == status) found.TrySetResult(progress.State);
        };
        return found.Task;
    }

    private static HttpResponseMessage Remote(HttpRequestMessage request, string body, string? etag)
    {
        if (request.Headers.Range?.Ranges.Single() is not { From: long start, To: long end })
            return Body(HttpStatusCode.OK, body, etag);
        var response = Body(HttpStatusCode.PartialContent, body[(int)start..((int)end + 1)], etag);
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, body.Length);
        return response;
    }

    private static HttpResponseMessage Body(HttpStatusCode status, string body, string? etag)
    {
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) };
        if (etag is not null) response.Headers.ETag = EntityTagHeaderValue.Parse(etag);
        return response;
    }

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> reply) => new(new Server(reply));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }

    private sealed class Server(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(reply(request));
    }
}
