using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DownloadManager.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DownloadManager.Tests;

public sealed class LifecycleRecoveryTests : IDisposable
{
    private static readonly Uri Url = new("https://files.example/artifact.bin");
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(8);
    private readonly string folder = Directory.CreateTempSubdirectory().FullName;
    private string Database => Path.Combine(folder, "downloads.db");

    [Fact]
    public async Task WorkerDisposalWaitsForCancellationCallbacksAndReleasesTheSource()
    {
        using var lifetime = new CancellationTokenSource();
        var run = new DownloadEngine.WorkerRun(lifetime.Token);
        var token = run.Token;
        using var allowCallback = new ManualResetEventSlim();
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() =>
        {
            callbackEntered.TrySetResult();
            allowCallback.Wait(TestDeadline);
        });
        run.Cancel();
        var disposal = run.DisposeAsync().AsTask();
        try
        {
            await callbackEntered.Task.WaitAsync(TestDeadline);
            Assert.False(disposal.IsCompleted);
        }
        finally { allowCallback.Set(); }
        await disposal.WaitAsync(TestDeadline);
        Assert.Throws<ObjectDisposedException>(() => _ = token.WaitHandle);
    }

    [Fact]
    public async Task IdleBodyTimesOutAndRetriesTheSegment()
    {
        var attempts = 0;
        var timedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new Server(request =>
        {
            if (request.Method == HttpMethod.Head || request.Headers.Range is not null)
                return Reply();
            if (Interlocked.Increment(ref attempts) != 1) return Reply();
            return new(HttpStatusCode.OK)
            {
                Content = new StreamContent(new BlockingBody(async token =>
                {
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                    finally { timedOut.TrySetResult(); }
                    return 0;
                }))
            };
        }));
        await using var engine = new DownloadEngine(client, Database, TimeSpan.FromMilliseconds(100));
        var task = WatchTerminal(engine);
        var download = await engine.AddAsync(new DownloadRequest(Url, folder));
        await engine.ResumeAsync(download.Id);
        await timedOut.Task.WaitAsync(TestDeadline);
        var result = await task.WaitAsync(TestDeadline);
        Assert.Equal(DownloadStatus.Completed, result.Status);
        Assert.Equal(2, attempts);
        Assert.Equal("good", await File.ReadAllTextAsync(result.Path));
    }

    [Fact]
    public async Task NewestResumeWinsAndWorkerJoinDoesNotBlockOtherJobs()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        using var client = new HttpClient(new Server(request =>
        {
            if (request.Method == HttpMethod.Head || request.Headers.Range is not null ||
                request.RequestUri != Url || Interlocked.Increment(ref attempts) != 1)
                return Reply();
            return new(HttpStatusCode.OK)
            {
                Content = new StreamContent(new BlockingBody(async token =>
                {
                    using var registration = token.Register(() => cancellationSeen.TrySetResult());
                    entered.TrySetResult();
                    await release.Task.WaitAsync(TestDeadline);
                    token.ThrowIfCancellationRequested();
                    return 0;
                }))
            };
        }));
        await using var engine = new DownloadEngine(client, Database);
        var item = await engine.AddAsync(new DownloadRequest(Url, folder));
        var finished = WatchTerminal(engine);
        await engine.ResumeAsync(item.Id);
        try
        {
            await entered.Task.WaitAsync(TestDeadline);
            var firstPause = engine.PauseAsync(item.Id);
            await cancellationSeen.Task.WaitAsync(TestDeadline);
            var other = await engine.AddAsync(new DownloadRequest(new Uri(Url, "other.bin"), folder))
                .WaitAsync(TestDeadline);
            Assert.NotEqual(item.Id, other.Id);
            var supersededResume = engine.ResumeAsync(item.Id);
            var newestPause = engine.PauseAsync(item.Id);
            var newestResume = engine.ResumeAsync(item.Id);
            Assert.False(firstPause.IsCompleted);
            release.TrySetResult();
            await Task.WhenAll(firstPause, supersededResume, newestPause, newestResume).WaitAsync(TestDeadline);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(DownloadStatus.Completed, (await finished.WaitAsync(TestDeadline)).Status);
        Assert.Equal(2, attempts);
    }

    [Theory]
    [InlineData("before", DownloadStatus.Completed)]
    [InlineData("after", DownloadStatus.Completed)]
    [InlineData("collision", DownloadStatus.Failed)]
    [InlineData("wrong-destination", DownloadStatus.Failed)]
    [InlineData("missing", DownloadStatus.Failed)]
    public async Task RecoversOnlyTheFileRecordedByFinalizationIntent(string scenario, DownloadStatus expected)
    {
        using var client = new HttpClient(new Server(_ => Reply()));
        DownloadState item;
        await using (var original = new DownloadEngine(client, Database))
            item = await original.AddAsync(new DownloadRequest(Url, folder));

        var staged = item.Path + "." + item.Id.ToString("N") + ".part";
        if (scenario is "before" or "collision") await File.WriteAllTextAsync(staged, "good");
        if (scenario == "after") await File.WriteAllTextAsync(item.Path, "good");
        if (scenario is "collision" or "wrong-destination") await File.WriteAllTextAsync(item.Path, "evil");
        var interrupted = item with
        {
            Status = DownloadStatus.Finalizing, Size = 4,
            Finalization = new(staged, 4, Convert.ToHexString(SHA256.HashData("good"u8)))
        };
        SetRow(item.Id, JsonSerializer.Serialize(interrupted));

        await using var restarted = new DownloadEngine(client, Database);
        var recovered = Assert.Single(await restarted.LoadAsync()).State;
        Assert.Equal(expected, recovered.Status);
        if (expected == DownloadStatus.Completed)
        {
            Assert.Null(recovered.Finalization);
            Assert.Equal("good", await File.ReadAllTextAsync(item.Path));
            Assert.False(File.Exists(staged));
        }
        else
        {
            Assert.NotNull(recovered.Finalization);
            Assert.Contains(scenario == "missing" ? "missing" : "conflict", recovered.Error);
            if (scenario != "missing") Assert.Equal("evil", await File.ReadAllTextAsync(item.Path));
            if (scenario == "collision") Assert.Equal("good", await File.ReadAllTextAsync(staged));
        }
    }

    [Fact]
    public async Task StartupQuarantinesCorruptRowsAndLoadsValidDownloads()
    {
        using var client = new HttpClient(new Server(_ => Reply()));
        DownloadState item;
        await using (var original = new DownloadEngine(client, Database))
            item = await original.AddAsync(new DownloadRequest(Url, folder));
        var corruptId = Guid.NewGuid();
        SetRow(corruptId, "{ truncated");

        await using var restarted = new DownloadEngine(client, Database);
        Assert.Equal(item.Id, Assert.Single(await restarted.LoadAsync()).State.Id);
        using var connection = new SqliteConnection("Data Source=" + Database);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT state FROM corrupt_downloads WHERE id=$id";
        command.Parameters.AddWithValue("$id", corruptId.ToString());
        Assert.Equal("{ truncated", command.ExecuteScalar());
        command.CommandText = "PRAGMA user_version";
        Assert.Equal(3L, command.ExecuteScalar());
    }

    [Fact]
    public async Task PeriodicCheckpointsCannotOverwriteAPauseOrResurrectADeletedJob()
    {
        using var client = new HttpClient(new Server(_ => Reply()));
        DownloadState item;
        await using (var engine = new DownloadEngine(client, Database))
            item = await engine.AddAsync(new DownloadRequest(Url, folder));

        await using var store = new DownloadStore(Database);
        var active = item with { Status = DownloadStatus.Downloading };
        for (var i = 0; i < 100; i++)
            store.QueueCheckpoint(active with { Size = i });
        var paused = item with { Status = DownloadStatus.Paused, Size = 100 };
        await store.SaveAsync(paused);
        var saved = Assert.Single(await store.LoadAsync());
        Assert.Equal(paused.Status, saved.Status);
        Assert.Equal(paused.Size, saved.Size);

        store.QueueCheckpoint(active);
        await store.DeleteAsync(item.Id);
        Assert.Empty(await store.LoadAsync());
    }

    private void SetRow(Guid id, string value)
    {
        using var connection = new SqliteConnection("Data Source=" + Database);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO downloads (id, state) VALUES ($id, $value)";
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    private static Task<DownloadState> WatchTerminal(DownloadEngine engine)
    {
        var result = new TaskCompletionSource<DownloadState>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.ProgressChanged += progress =>
        {
            if (progress.State.Status is DownloadStatus.Completed or DownloadStatus.Failed)
                result.TrySetResult(progress.State);
        };
        return result.Task;
    }

    private static HttpResponseMessage Reply() => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(Encoding.ASCII.GetBytes("good"))
    };

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(folder, recursive: true);
    }

    private sealed class Server(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(request));
    }

    private sealed class BlockingBody(Func<CancellationToken, Task<int>> read) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => new(read(token));
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
