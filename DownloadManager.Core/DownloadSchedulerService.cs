using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace DownloadManager.Core;

public enum DownloadPriority { Low, Normal, High }
public enum CompletionAction { None, OpenFile, OpenFolder, VerifyChecksum, DefenderScan, Sleep, Hibernate, Shutdown, ExtractArchive }

public sealed record QueueDefinition(string Name, TimeOnly? Opens = null, TimeOnly? Closes = null,
    DateTimeOffset? StartsAt = null, CompletionAction Action = CompletionAction.None, DateTimeOffset? ActionEnabledUtc = null)
{
    public const string Main = "Main Queue";

    internal bool IsOpen(DateTimeOffset now)
    {
        if (StartsAt is { } starts && now < starts) return false;
        if (Opens is not { } opens || Closes is not { } closes || opens == closes) return true;
        var time = TimeOnly.FromDateTime(now.LocalDateTime);
        return opens < closes ? time >= opens && time < closes : time >= opens || time < closes;
    }
}

public sealed record QueueAssignment(string QueueName = QueueDefinition.Main,
    DownloadPriority Priority = DownloadPriority.Normal, bool Held = false,
    bool Bypass = false, CompletionAction? Action = null, string? ExpectedSha256 = null);

public sealed record SchedulerConfiguration(int GlobalLimit = 3, int HostLimit = 2, QueueDefinition[]? Queues = null)
{
    [JsonIgnore] public QueueDefinition[] Definitions => Queues ?? [new(QueueDefinition.Main)];
}

public sealed record ScheduledActionResult(string Queue, string Target, string Outcome, DateTimeOffset? ThroughUtc = null);

internal sealed record SchedulerSnapshot
{
    public SchedulerConfiguration Configuration { get; init; } = new();
    public Dictionary<Guid, QueueAssignment> Jobs { get; init; } = [];
    public Dictionary<string, ScheduledActionResult> Actions { get; init; } = [];
}

public interface IDownloadCompletionActions
{
    Task<string> ExecuteAsync(CompletionAction action, string target, CancellationToken token);
}

public sealed class DownloadSchedulerService(DownloadEngine engine, IDownloadCompletionActions actions,
    TimeProvider? timeProvider = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource stop = new();
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly ArchiveExtractorService archives = new();
    public bool DeleteArchivesAfterExtraction { get; set; }
    private SchedulerSnapshot? state;
    private Task? loop;
    private Task? stopping;
    private Task? actionWork;
    private CancellationTokenSource? powerCountdown;

    public void Start()
    {
        lock (stop)
            if (!stop.IsCancellationRequested) loop ??= Task.Run(RunAsync);
    }

    public Task StopAsync()
    {
        lock (stop) return stopping ??= StopCoreAsync();
    }

    private async Task StopCoreAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        if (loop is not null) await loop.ConfigureAwait(false);
        // Join callers that were already inside a scheduler transaction when stop was signaled.
        await gate.WaitAsync().ConfigureAwait(false);
        gate.Release();
        if (actionWork is not null) await actionWork.ConfigureAwait(false);
        stop.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task EnsureLoadedAsync()
    {
        if (state is not null) return;
        await engine.LoadAsync().ConfigureAwait(false);
        state = await Task.Run(engine.LoadScheduler).ConfigureAwait(false);
        var interrupted = state.Actions.Where(pair => pair.Value.Outcome == "Running").ToArray();
        foreach (var pair in interrupted)
            state.Actions[pair.Key] = pair.Value with { Outcome = "Interrupted" };
        if (interrupted.Length != 0) await engine.SaveSchedulerAsync(state).ConfigureAwait(false);
    }

    public async Task<(SchedulerConfiguration Configuration, ScheduledActionResult[] Results)> GetSettingsAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync().ConfigureAwait(false);
            var configuration = state!.Configuration;
            return (configuration with { Queues = [.. configuration.Definitions] }, state.Actions.Values.Reverse().ToArray());
        }
        finally { gate.Release(); }
    }

    public async Task SetConfigurationAsync(SchedulerConfiguration configuration)
    {
        if (configuration.GlobalLimit is < 1 or > 32 || configuration.HostLimit is < 1 or > 32 ||
            configuration.Definitions.Any(queue => string.IsNullOrWhiteSpace(queue.Name) ||
                (queue.Opens is null) != (queue.Closes is null) || !Enum.IsDefined(queue.Action)) ||
            !configuration.Definitions.Any(queue => queue.Name == QueueDefinition.Main) ||
            configuration.Definitions.Select(queue => queue.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != configuration.Definitions.Length)
            throw new ArgumentException("Enter valid concurrency limits, queue names, and paired start/stop times.");
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            await EnsureLoadedAsync().ConfigureAwait(false);
            var previous = state!.Configuration.Definitions.ToDictionary(queue => queue.Name, StringComparer.OrdinalIgnoreCase);
            var queues = configuration.Definitions.Select(queue => queue with
            {
                ActionEnabledUtc = previous.TryGetValue(queue.Name, out var existing) && existing.Action == queue.Action
                    ? existing.ActionEnabledUtc : clock.GetUtcNow()
            }).ToArray();
            var updated = state with { Configuration = configuration with { Queues = queues } };
            await engine.SaveSchedulerAsync(updated).ConfigureAwait(false);
            state = updated;
            powerCountdown?.Cancel();
        }
        finally { gate.Release(); }
    }

    public async Task ChangeJobAsync(Guid id, Func<QueueAssignment, QueueAssignment> change)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            await EnsureLoadedAsync().ConfigureAwait(false);
            var job = (await engine.LoadAsync().ConfigureAwait(false)).FirstOrDefault(item => item.State.Id == id)?.State;
            if (job is null || job.Status is DownloadStatus.Completed or DownloadStatus.VerificationFailed) return;
            var assignment = change(Assignment(job) ?? new());
            ValidateAssignment(assignment);
            var updated = state! with { Jobs = new(state.Jobs) { [id] = assignment } };
            await engine.SaveSchedulerAsync(updated).ConfigureAwait(false);
            state = updated;
            if (!assignment.Held && job.Status is DownloadStatus.Queued or DownloadStatus.Paused)
                powerCountdown?.Cancel();
        }
        finally { gate.Release(); }
    }

    internal static void ValidateAssignment(QueueAssignment assignment)
    {
        if (string.IsNullOrWhiteSpace(assignment.QueueName) || !Enum.IsDefined(assignment.Priority) ||
            (assignment.Action is { } action && (!Enum.IsDefined(action) || IsPower(action))))
            throw new ArgumentException("Choose a valid queue, priority, and per-download action.");
        if (assignment.ExpectedSha256 is { } hash && (hash.Length != 64 || !hash.All(Uri.IsHexDigit)))
            throw new ArgumentException("Enter a 64-character SHA-256 checksum.");
    }

    public async Task ResumeAsync(Guid id, bool bypass = false)
    {
        await ChangeJobAsync(id, job => job with { Held = false, Bypass = bypass }).ConfigureAwait(false);
        await engine.QueueForRetryAsync(id).ConfigureAwait(false);
    }

    public async Task NotifyAdmissionAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { powerCountdown?.Cancel(); }
        finally { gate.Release(); }
    }

    public async Task PauseAsync(Guid id)
    {
        await ChangeJobAsync(id, job => job with { Held = true, Bypass = false }).ConfigureAwait(false);
        await engine.PauseAsync(id).ConfigureAwait(false);
    }

    public async Task PauseAllAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            await EnsureLoadedAsync().ConfigureAwait(false);
            var updated = state! with { Jobs = new(state.Jobs) };
            foreach (var item in await engine.LoadAsync().ConfigureAwait(false))
            {
                if (Assignment(item.State) is { } job && item.State.Status is DownloadStatus.Queued or
                    DownloadStatus.Paused or DownloadStatus.Downloading or DownloadStatus.Merging)
                    updated.Jobs[item.State.Id] = job with { Held = true, Bypass = false };
            }
            await engine.SaveSchedulerAsync(updated).ConfigureAwait(false);
            state = updated;
        }
        finally { gate.Release(); }
        await engine.PauseAllAsync().ConfigureAwait(false);
    }

    private QueueAssignment? Assignment(DownloadState job) =>
        state!.Jobs.GetValueOrDefault(job.Id) ?? job.Queue;

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            do
            {
                try { await TickAsync(stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    Trace.TraceWarning("Download scheduler cycle failed: {0}", DownloadStore.Redact(ex.Message));
                }
            } while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    internal async Task TickAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync().ConfigureAwait(false);
            var configuration = state!.Configuration;
            var definitions = configuration.Definitions.ToDictionary(queue => queue.Name, StringComparer.OrdinalIgnoreCase);
            var main = definitions[QueueDefinition.Main];
            var now = clock.GetLocalNow();
            var jobs = (await engine.LoadAsync(token).ConfigureAwait(false)).Select(item => item.State).ToArray();
            var assigned = jobs.Where(job => Assignment(job) is not null).Select(job =>
            {
                var assignment = Assignment(job)!;
                return (Job: job, Assignment: assignment, Queue: definitions.GetValueOrDefault(assignment.QueueName, main));
            }).ToArray();

            var closing = assigned.Where(item => !item.Assignment.Bypass && !item.Queue.IsOpen(now) &&
                item.Job.Status == DownloadStatus.Downloading).ToArray();
            await Task.WhenAll(closing.Select(item => engine.PauseAsync(item.Job.Id, token))).ConfigureAwait(false);
            var active = (await engine.LoadAsync(token).ConfigureAwait(false)).Select(item => item.State)
                .Where(job => job.Status is DownloadStatus.Downloading or DownloadStatus.Merging or DownloadStatus.Finalizing).ToArray();
            if (powerCountdown is not null && actionWork is { IsCompleted: false })
            {
                if (active.Length != 0 || assigned.Any(item => !item.Assignment.Held &&
                    item.Job.Status is DownloadStatus.Queued or DownloadStatus.Paused))
                    powerCountdown.Cancel();
                return;
            }
            var hosts = active.GroupBy(job => job.Url.IdnHost, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
            var slots = configuration.GlobalLimit - active.Length;
            var started = false;
            var candidates = assigned.Where(item => item.Job.Status is DownloadStatus.Queued or DownloadStatus.Paused &&
                !item.Assignment.Held && (item.Assignment.Bypass || item.Queue.IsOpen(now)))
                .OrderByDescending(item => item.Assignment.Bypass).ThenByDescending(item => item.Assignment.Priority)
                .ThenBy(item => item.Job.QueuedUtc).ThenBy(item => item.Job.Id);
            foreach (var item in candidates)
            {
                if (slots <= 0) break;
                var host = item.Job.Url.IdnHost;
                var count = hosts.GetValueOrDefault(host);
                if (count >= configuration.HostLimit) continue;
                await engine.ResumeAsync(item.Job.Id, token).ConfigureAwait(false);
                started = true;
                hosts[host] = count + 1;
                slots--;
            }

            if (actionWork is { IsCompleted: false }) return;
            foreach (var item in assigned.Where(item => item.Job.Status == DownloadStatus.Completed))
            {
                var action = item.Assignment.Action ?? item.Queue.Action;
                if (action is CompletionAction.None || IsPower(action)) continue;
                if (item.Assignment.Action is null && item.Queue.ActionEnabledUtc is { } enabled &&
                    !(item.Job.CompletedUtc >= enabled)) continue;
                var key = $"file:{item.Job.Id:D}:{action}";
                if (state.Actions.ContainsKey(key)) continue;
                await StartActionAsync(key, item.Queue.Name, item.Job, action, item.Assignment.ExpectedSha256)
                    .ConfigureAwait(false);
                return;
            }
            if (active.Length != 0 || started) return;
            foreach (var group in assigned.GroupBy(item => item.Queue))
            {
                if (!IsPower(group.Key.Action) || !group.Any(item => item.Job.CompletedUtc >= group.Key.ActionEnabledUtc) ||
                    group.Any(item => !item.Assignment.Held && item.Job.Status != DownloadStatus.Completed))
                    continue;
                var latest = group.Max(item => item.Job.CompletedUtc);
                var prefix = $"queue:{group.Key.Name}:{group.Key.Action}:";
                if (state.Actions.Any(entry => entry.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    entry.Value.ThroughUtc >= latest)) continue;
                await StartActionAsync(prefix + latest!.Value.UtcTicks, group.Key.Name, null, group.Key.Action, null, latest)
                    .ConfigureAwait(false);
                return;
            }
        }
        finally { gate.Release(); }
    }

    private async Task StartActionAsync(string key, string queue, DownloadState? job, CompletionAction action,
        string? expected, DateTimeOffset? through = null)
    {
        var target = job is null ? queue : Path.GetFileName(job.Path);
        var updated = state! with { Actions = new(state.Actions) { [key] = new(queue, target, "Running", through) } };
        await engine.SaveSchedulerAsync(updated).ConfigureAwait(false);
        state = updated;
        powerCountdown = IsPower(action) ? CancellationTokenSource.CreateLinkedTokenSource(stop.Token) : null;
        var cancellation = powerCountdown?.Token ?? stop.Token;
        actionWork = Task.Run(() => RunActionAsync(key, queue, job, action, expected, cancellation));
    }

    private async Task RunActionAsync(string key, string queue, DownloadState? job, CompletionAction action,
        string? expected, CancellationToken token)
    {
        string outcome;
        try
        {
            if (job is not null) engine.ValidateCompletedFile(job);
            if (action == CompletionAction.VerifyChecksum && job is not null)
            {
                await using var file = File.OpenRead(job.Path);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
                var mismatch = expected is not null && !string.Equals(hash, expected, StringComparison.OrdinalIgnoreCase);
                if (mismatch) await engine.MarkVerificationFailedAsync(job.Id).ConfigureAwait(false);
                outcome = mismatch ? "Verification failed" : $"SHA-256 {hash}";
            }
            else if (action == CompletionAction.ExtractArchive && job is not null)
            {
                var folder = await archives.ExtractAsync(job.Path, DeleteArchivesAfterExtraction, token).ConfigureAwait(false);
                outcome = $"Extracted to {Path.GetFileName(folder)}";
            }
            else
                outcome = await actions.ExecuteAsync(action, job?.Path ?? queue, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { outcome = "Canceled"; }
        catch (Exception ex) { outcome = DownloadStore.Redact(ex.Message); }
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var updated = state! with { Actions = new(state.Actions) { [key] = state.Actions[key] with { Outcome = outcome } } };
            await engine.SaveSchedulerAsync(updated).ConfigureAwait(false);
            state = updated;
        }
        catch (Exception ex) { Trace.TraceWarning("Could not save action result: {0}", DownloadStore.Redact(ex.Message)); }
        finally
        {
            powerCountdown?.Dispose();
            powerCountdown = null;
            gate.Release();
        }
    }

    public static bool IsPower(CompletionAction action) => action is CompletionAction.Sleep or CompletionAction.Hibernate or CompletionAction.Shutdown;
}
