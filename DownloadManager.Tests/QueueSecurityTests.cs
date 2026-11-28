using System.Net;
using System.Threading.Channels;
using DownloadManager.Core;
using Xunit;

namespace DownloadManager.Tests;

public sealed class QueueSecurityTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory().FullName;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);

    [Theory]
    [InlineData("..\\evil.exe")]
    [InlineData("CON.mp4")]
    [InlineData("NUL.txt")]
    [InlineData("COM9.log")]
    [InlineData("video.mp4.")]
    [InlineData("video.mp4 ")]
    public void RejectsUnsafeWindowsNames(string name) =>
        Assert.Throws<ArgumentException>(() => new SafePathValidator().Destination(folder, name));

    [Fact]
    public async Task ConcurrentReservationsUseDistinctNamesAndPreserveExistingFiles()
    {
        var original = Path.Combine(folder, "video.mp4");
        await File.WriteAllTextAsync(original, "original");
        var validator = new SafePathValidator();
        var paths = await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(_ => Task.Run(() => validator.Reserve(folder, "video.mp4", Guid.NewGuid()))));
        Assert.Equal(12, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(paths, path => Assert.True(File.Exists(path + ".zak-reservation")));
        Assert.Equal("original", await File.ReadAllTextAsync(original));
    }

    [Theory]
    [InlineData("https://example.com/chunk.ts", true)]
    [InlineData("https://other-cdn.net/chunk.ts", false)]
    [InlineData("http://example.com/chunk.ts", false)]
    [InlineData("https://example.com:8443/chunk.ts", false)]
    public async Task AdaptiveSegmentsOnlyReceiveCredentialsOnTheExactManifestOrigin(string segment, bool expected)
    {
        var calls = 0;
        using var client = new HttpClient(new Handler((request, _) =>
        {
            calls++;
            Assert.Equal(expected, request.Headers.Contains("Cookie"));
            Assert.Equal(expected, request.Headers.Contains("Authorization"));
            return Task.FromResult(Response());
        }));
        var engine = new AdaptiveStreamDownloadEngine(new HttpDownloadSource(client, Deadline), new FfmpegMuxerService());
        using var response = await engine.GetAsync(new("https://example.com/master.m3u8"), new(segment), null,
            new DownloadHeaders(Cookies: "session=private", Authorization: "Bearer private"), CancellationToken.None);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SchedulerEnforcesBothCapsAndChoosesTheHighestEligiblePriority()
    {
        var started = Channel.CreateUnbounded<string>();
        var release = new Dictionary<string, TaskCompletionSource>(StringComparer.Ordinal)
        {
            ["/a-hold"] = NewSignal(), ["/b-hold"] = NewSignal(), ["/a-high"] = NewSignal(),
            ["/b-high"] = NewSignal(), ["/c-low"] = NewSignal()
        };
        using var client = new HttpClient(new Handler(async (request, token) =>
        {
            if (request.Method != HttpMethod.Head && request.Headers.Range is null)
            {
                var path = request.RequestUri!.AbsolutePath;
                await started.Writer.WriteAsync(path, token);
                await release[path].Task.WaitAsync(token);
            }
            return Response();
        }));
        await using var engine = new DownloadEngine(client, Path.Combine(folder, "scheduler.db"));
        await using var scheduler = new DownloadSchedulerService(engine, new NoActions());
        await scheduler.SetConfigurationAsync(new(GlobalLimit: 2, HostLimit: 1,
            Queues: [new(QueueDefinition.Main), new("Night")]));
        async Task<DownloadState> Add(string host, string path, DownloadPriority priority, string queue = QueueDefinition.Main) =>
            await engine.AddAsync(new(new Uri($"https://{host}{path}"), folder, Queue: new(queue, priority)));
        var a = await Add("a.example", "/a-hold", DownloadPriority.Low);
        var b = await Add("b.example", "/b-hold", DownloadPriority.Low);
        await scheduler.TickAsync();
        var initial = new[] { await Next(), await Next() };
        Assert.Contains("/a-hold", initial);
        Assert.Contains("/b-hold", initial);
        await Add("a.example", "/a-high", DownloadPriority.High);
        await Add("c.example", "/c-low", DownloadPriority.Low);
        await Add("b.example", "/b-high", DownloadPriority.High, "Night");
        await scheduler.TickAsync();
        Assert.False(started.Reader.TryRead(out _));
        await Finish(b, "/b-hold");
        await scheduler.TickAsync();
        Assert.Equal("/b-high", await Next());
        Assert.False(started.Reader.TryRead(out _));
        await Finish(a, "/a-hold");
        await scheduler.TickAsync();
        Assert.Equal("/a-high", await Next());
        Assert.False(started.Reader.TryRead(out _));

        Task<string> Next() => started.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        async Task Finish(DownloadState job, string path)
        {
            var done = NewSignal();
            void Observe(DownloadProgress progress)
            {
                if (progress.State.Id == job.Id && progress.State.Status == DownloadStatus.Completed) done.TrySetResult();
            }
            engine.ProgressChanged += Observe;
            try
            {
                release[path].TrySetResult();
                await done.Task.WaitAsync(Deadline);
            }
            finally { engine.ProgressChanged -= Observe; }
        }
    }

    [Fact]
    public void QueueWindowsSupportOvernightRangesAndOneTimeStarts()
    {
        var now = new DateTimeOffset(DateTime.Today.AddHours(2));
        Assert.True(new QueueDefinition("Night", new(22, 0), new(6, 0)).IsOpen(now));
        Assert.False(new QueueDefinition("Day", new(6, 0), new(22, 0)).IsOpen(now));
        Assert.False(new QueueDefinition("Later", StartsAt: now.AddMinutes(1)).IsOpen(now));
    }

    [Fact]
    public async Task SchedulerRestoresQueueConfigurationAndPersistsVerificationFailure()
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Response())));
        var database = Path.Combine(folder, "scheduler.db");
        Guid id;
        await using (var engine = new DownloadEngine(client, database))
        await using (var scheduler = new DownloadSchedulerService(engine, new NoActions()))
        {
            await scheduler.SetConfigurationAsync(new(3, 1, [new(QueueDefinition.Main), new("Night")]));
            id = (await engine.AddAsync(new(new("https://example.com/file"), folder,
                Queue: new("Night", Action: CompletionAction.VerifyChecksum, ExpectedSha256: new string('0', 64))))).Id;
        }
        await using var restarted = new DownloadEngine(client, database);
        await using var resumed = new DownloadSchedulerService(restarted, new NoActions());
        var (configuration, _) = await resumed.GetSettingsAsync();
        Assert.Equal(1, configuration.HostLimit);
        Assert.Contains(configuration.Definitions, queue => queue.Name == "Night");
        var finished = NewSignal();
        var mismatch = NewSignal();
        restarted.ProgressChanged += progress =>
        {
            if (progress.State.Id != id) return;
            if (progress.State.Status == DownloadStatus.Completed) finished.TrySetResult();
            if (progress.State.Status == DownloadStatus.VerificationFailed) mismatch.TrySetResult();
        };
        await resumed.TickAsync();
        await finished.Task.WaitAsync(Deadline);
        await resumed.TickAsync();
        await mismatch.Task.WaitAsync(Deadline);
        Assert.Equal(DownloadStatus.VerificationFailed, Assert.Single(await restarted.LoadAsync()).State.Status);
    }

    [Fact]
    public void DiagnosticRedactionRecognizesCaseAndEscapedParameterNames()
    {
        const string raw = "https://example.com/file?part=1&%74oken=secret&X-Amz-Signature=private";
        Assert.Equal("https://example.com/file?part=1&%74oken=[redacted]&X-Amz-Signature=[redacted]",
            DownloadStore.Redact(raw));
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static HttpResponseMessage Response() => new(HttpStatusCode.OK) { Content = new ByteArrayContent("test"u8.ToArray()) };
    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(folder, recursive: true);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class NoActions : IDownloadCompletionActions
    {
        public Task<string> ExecuteAsync(CompletionAction action, string target, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected external action.");
    }
}
