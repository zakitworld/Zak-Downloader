using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using DownloadManager.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DownloadManager.Tests;

public sealed class DownloadSafetyTests : IAsyncLifetime
{
    private static readonly Uri Url = new("https://files.example/file.bin");
    private readonly string folder = Directory.CreateTempSubdirectory().FullName;
    private readonly List<DownloadEngine> engines = [];

    [Theory]
    [InlineData(HttpStatusCode.PreconditionFailed)]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.PartialContent)]
    public async Task RejectsReplacementAfterWritingAnEarlierRange(HttpStatusCode replacementStatus)
    {
        var firstRangeWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new ConcurrentQueue<(string? Range, string? IfRange, string? IfMatch)>();
        var replaced = false;
        using var client = new HttpClient(new Server(async (request, token) =>
        {
            var range = request.Headers.Range?.Ranges.Single();
            requests.Enqueue((request.Headers.Range?.ToString(), request.Headers.IfRange?.ToString(),
                request.Headers.IfMatch.SingleOrDefault()?.ToString()));
            if (range is { From: 4 })
            {
                await firstRangeWritten.Task.WaitAsync(token);
                Volatile.Write(ref replaced, true);
                return replacementStatus == HttpStatusCode.PartialContent
                    ? Partial("BBBB", 4, 7, 8, "\"v2\"")
                    : Response(replacementStatus, "BBBBBBBB", "\"v2\"");
            }
            var current = Volatile.Read(ref replaced);
            var tag = current ? "\"v2\"" : "\"v1\"";
            if (request.Method == HttpMethod.Head || range is null)
                return Response(HttpStatusCode.OK, current ? "BBBBBBBB" : "AAAAAAAA", tag);
            return range.To == 0 ? Partial(current ? "B" : "A", 0, 0, 8, tag)
                : Partial("AAAA", 0, 3, 8, tag);
        }));

        var engine = Engine(client);
        engine.ProgressChanged += progress =>
        {
            if (progress.State.BytesWritten == 4)
                firstRangeWritten.TrySetResult();
        };
        var result = await RunAsync(engine);
        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal("BBBBBBBB", await File.ReadAllTextAsync(result.Path));
        Assert.Contains(("bytes=0-3", "\"v1\"", "\"v1\""), requests);
        Assert.Contains(("bytes=4-7", "\"v1\"", "\"v1\""), requests);
        Assert.Contains((null, null, "\"v2\""), requests);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("W/\"v1\"", false)]
    [InlineData("\"v1\"", true)]
    public async Task UsesSingleStreamWithoutConfirmedRangesAndStrongTag(string? tag, bool ignoresRange)
    {
        var ranges = new ConcurrentQueue<string>();
        using var client = new HttpClient(new Server((request, _) =>
        {
            if (request.Headers.Range is { } range)
            {
                ranges.Enqueue(range.ToString());
                if (!ignoresRange) return Task.FromResult(Partial("A", 0, 0, 8, tag));
            }
            var response = Response(HttpStatusCode.OK, "ABCDEFGH", tag);
            response.Headers.AcceptRanges.Add("bytes");
            return Task.FromResult(response);
        }));
        var result = await RunAsync(Engine(client));
        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal("ABCDEFGH", await File.ReadAllTextAsync(result.Path));
        Assert.All(ranges, range => Assert.Equal("bytes=0-0", range));
        Assert.NotEmpty(ranges);
    }

    [Fact]
    public async Task ReconcilesAcceptedRequestAcrossRestartWithoutDuplicateJobs()
    {
        using var client = new HttpClient(new Server((_, _) => Task.FromResult(Response(HttpStatusCode.OK, "data"))));
        var engine = Engine(client);
        var id = Guid.NewGuid().ToString("D");
        await engine.RecordTakeoverAsync(id, DateTimeOffset.UtcNow.AddMinutes(2));
        var request = new DownloadRequest(Url, folder);
        var attempts = await Task.WhenAll(engine.AcceptTakeoverAsync(id, request), engine.AcceptTakeoverAsync(id, request));
        Assert.Single(attempts, attempt => attempt.Created);
        var restarted = Engine(client);
        var status = await restarted.GetTakeoverStatusAsync(id);
        Assert.Equal(TakeoverStatus.Accepted, status!.Status);
        Assert.Equal(status, (await restarted.AcceptTakeoverAsync(id, request)).Request);
        Assert.Equal(status, await restarted.RecordTakeoverAsync(id, DateTimeOffset.UtcNow, reject: true));
        Assert.Equal(status.DownloadId, Assert.Single(await restarted.LoadAsync()).State.Id);
    }

    [Fact]
    public async Task RejectionAndExpiryPreventLateAdmission()
    {
        using var client = new HttpClient(new Server((_, _) => throw new InvalidOperationException("Unexpected download")));
        var engine = Engine(client);
        var dismissed = Guid.NewGuid().ToString("D");
        var expired = Guid.NewGuid().ToString("D");
        await engine.RecordTakeoverAsync(dismissed, DateTimeOffset.UtcNow.AddMinutes(2));
        await engine.RecordTakeoverAsync(dismissed, DateTimeOffset.UtcNow, reject: true);
        await engine.RecordTakeoverAsync(expired, DateTimeOffset.UtcNow.AddMinutes(-1));
        foreach (var id in new[] { dismissed, expired })
        {
            var result = await engine.AcceptTakeoverAsync(id, new DownloadRequest(Url, folder));
            Assert.False(result.Created);
            Assert.Equal(TakeoverStatus.Rejected, result.Request!.Status);
        }
        Assert.Empty(await engine.LoadAsync());
    }

    [Theory]
    [InlineData(false, "\"v1\"", "bytes=2-3")]
    [InlineData(true, "\"v1\"", "bytes=0-3")]
    [InlineData(false, "\"v2\"", "bytes=0-3")]
    public async Task ResumesOnlyValidExtentsOfTheSameRevision(bool overlap, string tag,
        string expectedRange)
    {
        var requests = new ConcurrentQueue<string>();
        using var client = new HttpClient(new Server((request, _) =>
        {
            if (request.Headers.Range?.Ranges.Single() is not { From: long start, To: long end })
                return Task.FromResult(Response(HttpStatusCode.OK, "01234567", tag));
            requests.Enqueue(request.Headers.Range.ToString());
            return Task.FromResult(Partial("01234567"[(int)start..((int)end + 1)], start, end, 8, tag));
        }));
        var item = await Engine(client).AddAsync(new DownloadRequest(Url, folder, SegmentCount: 2));
        var saved = item with
        {
            Status = DownloadStatus.Paused, SupportsRanges = true, Size = 8, ETag = "\"v1\"",
            ResourceKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Url.AbsoluteUri))),
            Segments = [new(0, 2, 3), new(overlap ? 3 : 4, 4, 7)]
        };
        await File.WriteAllTextAsync(saved.Path + "." + saved.Id.ToString("N") + ".part",
            tag == "\"v1\"" && !overlap ? "01......" : "AA......");
        using (var db = new SqliteConnection("Data Source=" + Path.Combine(folder, "downloads.db")))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE downloads SET state=$state WHERE id=$id";
            command.Parameters.AddWithValue("$state", JsonSerializer.Serialize(saved));
            command.Parameters.AddWithValue("$id", saved.Id.ToString());
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        var result = await RunAsync(Engine(client), saved.Id);
        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Contains(expectedRange, requests);
        Assert.Equal("01234567", await File.ReadAllTextAsync(result.Path));
    }

    private DownloadEngine Engine(HttpClient client)
    {
        var engine = new DownloadEngine(client, Path.Combine(folder, "downloads.db"));
        engines.Add(engine);
        return engine;
    }

    private async Task<DownloadState> RunAsync(DownloadEngine engine, Guid? downloadId = null)
    {
        var finished = new TaskCompletionSource<DownloadState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.ProgressChanged += progress =>
        {
            if (progress.State.Status is DownloadStatus.Completed or DownloadStatus.Failed)
                finished.TrySetResult(progress.State);
        };
        var id = downloadId ?? (await engine.AddAsync(new DownloadRequest(Url, folder, SegmentCount: 2))).Id;
        await engine.ResumeAsync(id);
        return await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string body, string? tag = null)
    {
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes(body)) };
        if (tag is not null) response.Headers.ETag = EntityTagHeaderValue.Parse(tag);
        return response;
    }

    private static HttpResponseMessage Partial(string body, long start, long end, long total, string? tag)
    {
        var response = Response(HttpStatusCode.PartialContent, body, tag);
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, total);
        return response;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var engine in engines) await engine.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(folder, recursive: true);
    }

    private sealed class Server(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            respond(request, token);
    }
}
