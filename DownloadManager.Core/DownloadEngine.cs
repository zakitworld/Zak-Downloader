using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace DownloadManager.Core;

public sealed partial class DownloadEngine(HttpClient client, string databasePath, TimeSpan? bodyIdleTimeout = null,
    SafePathValidator? pathValidator = null)
    : IAsyncDisposable
{
    private enum JobIntent { Paused, Running, Deleting }

    private sealed class Entry(DownloadState state, DownloadHeaders? headers = null)
    {
        public DownloadProgress Progress = new(state);
        public long GenerationId;
        public JobIntent Intent;
        public WorkerRun? Run;
        public bool NeedsCommit;
        public DownloadHeaders? Headers = headers;
        public TaskCompletionSource? Replacement;
    }

    internal sealed class WorkerRun(CancellationToken lifetime) : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        private readonly object sync = new();
        private Task? cancellation;
        private bool disposing;

        public CancellationToken Token => stop.Token;
        public Task Work { get; set; } = Task.CompletedTask;

        public void Cancel()
        {
            lock (sync)
                if (!disposing) cancellation ??= stop.CancelAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Task? callbacks;
            lock (sync)
            {
                disposing = true;
                callbacks = cancellation;
            }
            try { if (callbacks is not null) await callbacks.ConfigureAwait(false); }
            catch (Exception ex) { Trace.TraceError(ex.ToString()); }
            finally { stop.Dispose(); }
        }
    }

    private sealed class Segment(SegmentProgress initial)
    {
        private long offset = initial.CurrentOffset;
        public SegmentProgress Snapshot() => initial with { CurrentOffset = Interlocked.Read(ref offset) };
        public void Advance(int count) => Interlocked.Add(ref offset, count);
        public void Reset() => Interlocked.Exchange(ref offset, initial.StartOffset);
    }

    private readonly HttpDownloadSource source = new(client, bodyIdleTimeout ?? TimeSpan.FromSeconds(30));
    private readonly FfmpegMuxerService muxer = new();
    public YtDlpService MediaExtractor { get; } = new();
    private AdaptiveStreamDownloadEngine AdaptiveEngine => new(source, muxer, paths);
    private readonly DownloadStore store = new(databasePath);
    private volatile SafePathValidator paths = pathValidator ?? new();
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<Guid, Entry> entries = [];
    private readonly TokenBucket globalBucket = new();
    private readonly CancellationTokenSource admissions = new();
    private readonly CancellationTokenSource workerLifetime = new();
    private bool initialized;
    private Task? disposal;

    public string? FfmpegPath
    {
        get => muxer.ConfiguredPath;
        set { muxer.ConfiguredPath = value; MediaExtractor.FfmpegPath = value; }
    }

    public async Task<StreamQuality[]> InspectStreamAsync(Uri url, DownloadHeaders? headers = null,
        CancellationToken token = default)
    {
        using var inspection = CancellationTokenSource.CreateLinkedTokenSource(token, admissions.Token);
        token = inspection.Token;
        token.ThrowIfCancellationRequested();
        ValidateDownloadUrl(url);
        if (!AdaptiveManifest.Matches(url) &&
            !(await source.ProbeAsync(url, headers, token).ConfigureAwait(false)).Adaptive)
            return [];
        return (await AdaptiveEngine.InspectAsync(url, headers, token).ConfigureAwait(false))
            .Select(item => item.Quality).OrderByDescending(item => item.Height)
            .ThenByDescending(item => item.Bandwidth).ToArray();
    }

    public long GlobalBytesPerSecond { get => globalBucket.Rate; set => globalBucket.Rate = value; }
    public event Action<DownloadProgress>? ProgressChanged;

    internal SchedulerSnapshot LoadScheduler() => store.LoadScheduler();
    internal Task SaveSchedulerAsync(SchedulerSnapshot state) => store.SaveSchedulerAsync(state);
    public void ValidateDownloadDirectory(string path) => paths.DirectoryPath(path);
    public void SetPathPolicy(SafePathValidator policy) => paths = policy;

    internal async Task QueueForRetryAsync(Guid id)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (admissions.IsCancellationRequested || !entries.TryGetValue(id, out var entry) ||
                entry.Progress.State.Status != DownloadStatus.Failed) return;
            var state = entry.Progress.State with { Status = DownloadStatus.Paused };
            await store.SaveAsync(state).ConfigureAwait(false);
            Publish(entry, new DownloadProgress(state));
        }
        finally { gate.Release(); }
    }

    public void ValidateCompletedFile(DownloadState state)
    {
        paths.ValidateStored(state);
        if (!File.Exists(state.Path)) throw new FileNotFoundException("The completed download is missing.");
    }

    internal async Task MarkVerificationFailedAsync(Guid id)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!entries.TryGetValue(id, out var entry) || entry.Progress.State.Status != DownloadStatus.Completed) return;
            var state = entry.Progress.State with { Status = DownloadStatus.VerificationFailed, Error = "The SHA-256 checksum did not match." };
            await store.SaveAsync(state).ConfigureAwait(false);
            Publish(entry, new DownloadProgress(state));
        }
        finally { gate.Release(); }
    }

    public async Task<DownloadProgress[]> LoadAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!initialized)
            {
                var stored = await store.LoadAsync().ConfigureAwait(false);
                var sourceHeaders = await Task.Run(store.LoadSourceHeaders, token).ConfigureAwait(false);
                foreach (var saved in stored)
                {
                    try { paths.ValidateStored(saved); }
                    catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                    {
                        var blocked = saved with { Status = DownloadStatus.Failed, Error = "Unsafe saved download path." };
                        await store.SaveAsync(blocked).ConfigureAwait(false);
                        entries[saved.Id] = new Entry(blocked);
                        continue;
                    }
                    var recovered = saved.Status switch
                    {
                        DownloadStatus.Downloading or DownloadStatus.Merging => saved with { Status = DownloadStatus.Paused },
                        DownloadStatus.Finalizing => await RecoverFinalizationAsync(saved, token).ConfigureAwait(false),
                        DownloadStatus.Paused when saved.Finalization is not null =>
                            await RecoverFinalizationAsync(saved, token).ConfigureAwait(false),
                        _ => saved
                    };
                    if (recovered != saved)
                        await store.SaveAsync(recovered).ConfigureAwait(false);
                    if (recovered is { Status: DownloadStatus.Completed, IsAdaptive: true })
                        CleanupAdaptive(recovered.Id);
                    if (recovered.Status == DownloadStatus.Completed)
                    {
                        SafePathValidator.Release(recovered.Path, recovered.Id);
                        if (recovered.Media is not null) CleanupMedia(recovered.Id);
                    }
                    var headers = recovered.Status is DownloadStatus.Completed or DownloadStatus.LinkExpired
                        ? null : sourceHeaders.GetValueOrDefault(saved.Id);
                    entries[saved.Id] = new Entry(recovered, headers);
                }
                foreach (var item in entries.Values.ToArray())
                    if (item.Progress.State.Status == DownloadStatus.Completed) Supersede(item.Progress.State, notify: false);
                initialized = true;
            }
            return entries.Values.Select(entry => Copy(Volatile.Read(ref entry.Progress))).ToArray();
        }
        finally { gate.Release(); }
    }

    public async Task<DownloadState> AddAsync(DownloadRequest request, CancellationToken token = default) =>
        (await AddCoreAsync(request, null, token).ConfigureAwait(false))!;

    public async Task<TakeoverRequest?> GetTakeoverStatusAsync(string requestId, CancellationToken token = default)
    {
        await LoadAsync(token).ConfigureAwait(false);
        return await Task.Run(() => store.GetTakeover(requestId), token).ConfigureAwait(false);
    }

    public async Task<TakeoverRequest> RecordTakeoverAsync(string requestId, DateTimeOffset expires,
        bool reject = false, CancellationToken token = default)
    {
        await LoadAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return await store.RecordTakeoverAsync(requestId, expires, reject).ConfigureAwait(false);
    }

    public async Task<(TakeoverRequest? Request, bool Created)> AcceptTakeoverAsync(string requestId,
        DownloadRequest request, CancellationToken token = default)
    {
        var existing = await GetTakeoverStatusAsync(requestId, token).ConfigureAwait(false);
        if (existing?.Status != TakeoverStatus.PendingProposal)
            return (existing, false);
        var state = await AddCoreAsync(request, requestId, token).ConfigureAwait(false);
        return (await GetTakeoverStatusAsync(requestId).ConfigureAwait(false), state is not null);
    }

    private async Task<DownloadState?> AddCoreAsync(DownloadRequest request, string? takeoverId, CancellationToken token)
    {
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(token, admissions.Token);
        token = admission.Token;
        token.ThrowIfCancellationRequested();
        if (request.Media is { } media)
        {
            BatchUrlGenerator.ParseUrl(request.Url.AbsoluteUri);
            YtDlpService.ValidateSelection(media);
        }
        else ValidateDownloadUrl(request.Url);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.SegmentCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(request.SegmentCount, 32);
        ArgumentOutOfRangeException.ThrowIfNegative(request.BytesPerSecond);
        if (request.Queue is { } assignment) DownloadSchedulerService.ValidateAssignment(assignment);
        var directory = paths.DirectoryPath(request.Directory);
        await LoadAsync(token).ConfigureAwait(false);

        RemoteFile? remote = null;
        if (request.Media is null && !AdaptiveManifest.Matches(request.Url) && request.QualityId is null)
        {
            try { remote = await source.ProbeAsync(request.Url, request.Headers, token).ConfigureAwait(false); }
            catch (HttpRequestException) { token.ThrowIfCancellationRequested(); }
        }

        var adaptive = request.Media is null &&
            (request.QualityId is not null || AdaptiveManifest.Matches(request.Url) || remote?.Adaptive == true);
        var suggested = request.Media?.Title ?? remote?.Name ?? Uri.UnescapeDataString(request.Url.Segments.LastOrDefault() ?? "");
        var name = string.IsNullOrEmpty(request.FileName) ? SafePathValidator.SuggestedName(suggested)
            : SafePathValidator.FileName(request.FileName);

        if (request.Media is { } selected)
            name = Path.ChangeExtension(name, "." + YtDlpService.Extension(selected.Output));
        else if (adaptive)
            name = Path.ChangeExtension(name, ".mp4");
        var expectedSize = request.Media?.EstimatedBytes ?? remote?.Length;

        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (takeoverId is not null && store.GetTakeover(takeoverId)?.Status != TakeoverStatus.PendingProposal)
                return null;
            var id = Guid.NewGuid();
            var duplicate = FindDuplicate(request.Url, directory, name, expectedSize, request.Media);
            OverwriteTarget? overwrite = null;
            string destination;
            if (request.DuplicatePolicy == DuplicatePolicy.Overwrite)
            {
                if (duplicate is null || duplicate.Id != request.ExpectedDuplicateId || !CanOverwrite(duplicate))
                    throw new IOException("Only the confirmed completed file can be overwritten.");
                if (!string.Equals(Path.GetExtension(duplicate.Path), Path.GetExtension(name), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The replacement output must have the same file extension.");
                var file = new FileInfo(duplicate.Path);
                destination = paths.ReserveOverwrite(Path.GetDirectoryName(file.FullName)!, file.Name, id);
                overwrite = new(duplicate.Id, file.Length, file.CreationTimeUtc, file.LastWriteTimeUtc);
            }
            else
            {
                if (duplicate is not null && request.DuplicatePolicy != DuplicatePolicy.Rename)
                    throw new DuplicateDownloadException(duplicate, CanOverwrite(duplicate));
                destination = paths.Reserve(directory, name, id, candidate => entries.Values.Any(entry =>
                    string.Equals(entry.Progress.State.Path, candidate, StringComparison.OrdinalIgnoreCase)));
            }

            var state = new DownloadState(id, request.Url, destination, request.SegmentCount, request.BytesPerSecond,
                adaptive ? null : remote?.Length, false, null, null, DownloadStatus.Queued, null, [],
                IsAdaptive: adaptive, QualityId: request.QualityId, Queue: request.Queue, QueuedUtc: DateTimeOffset.UtcNow,
                OriginalFileName: name, Media: request.Media, Overwrite: overwrite, ExpectedSize: expectedSize);
            var committed = false;
            try
            {
                if (state.Media is not null && request.Headers is not null)
                {
                    if (!await store.ReplaceSourceAsync(state, request.Headers, takeoverId).ConfigureAwait(false)) return null;
                }
                else if (takeoverId is null) await store.SaveAsync(state).ConfigureAwait(false);
                else if (!await store.AcceptTakeoverAsync(takeoverId, state).ConfigureAwait(false)) return null;
                committed = true;
            }
            finally { if (!committed) SafePathValidator.Release(destination, id); }
            var entry = new Entry(state, request.Headers);
            entries.Add(id, entry);
            Publish(entry, new DownloadProgress(state));
            return state;
        }
        finally { gate.Release(); }
    }

    public async Task ResumeAsync(Guid id, CancellationToken token = default)
    {
        await LoadAsync(token).ConfigureAwait(false);
        Entry entry;
        long generation;
        WorkerRun? prior;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (admissions.IsCancellationRequested || !entries.TryGetValue(id, out entry!) ||
                entry.Progress.State.Status is DownloadStatus.Completed or DownloadStatus.VerificationFailed or DownloadStatus.LinkExpired or DownloadStatus.Superseded ||
                entry.Replacement is not null ||
                (entry.Intent == JobIntent.Running && entry.Run is { Work.IsCompleted: false }))
                return;
            generation = Interlocked.Increment(ref entry.GenerationId);
            entry.Intent = JobIntent.Running;
            prior = entry.Run;
        }
        finally { gate.Release(); }
        if (prior is { Work.IsCompleted: false })
            await prior.Work.WaitAsync(token).ConfigureAwait(false);

        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (generation != entry.GenerationId || admissions.IsCancellationRequested || entry.Replacement is not null ||
                entry.Progress.State.Status is DownloadStatus.Completed or DownloadStatus.VerificationFailed or DownloadStatus.Superseded)
                return;
            var state = entry.Progress.State with
            {
                Status = entry.Progress.State.Finalization is null ? DownloadStatus.Downloading : DownloadStatus.Finalizing,
                LastTry = DateTimeOffset.UtcNow, Error = null, TechnicalDetails = null
            };
            await store.SaveAsync(state).ConfigureAwait(false);
            entry.NeedsCommit = false;
            Publish(entry, new DownloadProgress(state));
            var run = new WorkerRun(workerLifetime.Token);
            entry.Run = run;
            run.Work = Task.Run(async () =>
            {
                try { await RunAsync(entry, generation, state, run.Token).ConfigureAwait(false); }
                finally { await run.DisposeAsync().ConfigureAwait(false); }
            });
        }
        finally { gate.Release(); }
    }

    public async Task PauseAsync(Guid id, CancellationToken token = default)
    {
        await LoadAsync(token).ConfigureAwait(false);
        Entry? entry;
        WorkerRun? run;
        long generation;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!entries.TryGetValue(id, out entry) || entry.Intent == JobIntent.Deleting) return;
            (generation, run) = Signal(entry, JobIntent.Paused);
        }
        finally { gate.Release(); }
        await FinishPauseAsync(entry, generation, run).ConfigureAwait(false);
    }

    public async Task PauseAllAsync(CancellationToken token = default)
    {
        await LoadAsync(token).ConfigureAwait(false);
        (Entry Entry, long Generation, WorkerRun? Run)[] pending;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            pending = entries.Values.Select(entry =>
            {
                var (generation, run) = entry.Intent == JobIntent.Deleting && !admissions.IsCancellationRequested
                    ? (entry.GenerationId, entry.Run) : Signal(entry, JobIntent.Paused);
                return (entry, generation, run);
            }).ToArray();
        }
        finally { gate.Release(); }
        await Task.WhenAll(pending.Select(item => FinishPauseAsync(item.Entry, item.Generation, item.Run)))
            .ConfigureAwait(false);
    }

    private static (long Generation, WorkerRun? Run) Signal(Entry entry, JobIntent intent)
    {
        var generation = Interlocked.Increment(ref entry.GenerationId);
        entry.Intent = intent;
        entry.Run?.Cancel();
        return (generation, entry.Run);
    }

    private async Task FinishPauseAsync(Entry entry, long generation, WorkerRun? run)
    {
        if (run is null) return;
        Exception? workerError = null;
        try { await run.Work.ConfigureAwait(false); }
        catch (Exception ex) { workerError = ex; }
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generation == entry.GenerationId && entry.Intent == JobIntent.Paused)
            {
                var progress = Volatile.Read(ref entry.Progress);
                if (entry.NeedsCommit)
                {
                    await store.SaveAsync(progress.State).ConfigureAwait(false);
                    entry.NeedsCommit = false;
                }
                else if (workerError is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(workerError);
                Publish(entry, progress);
            }
        }
        finally { gate.Release(); }
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken token = default)
    {
        await LoadAsync(token).ConfigureAwait(false);
        Entry entry;
        WorkerRun? run;
        long generation;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (admissions.IsCancellationRequested || !entries.TryGetValue(id, out entry!) || entry.Replacement is not null)
                return false;
            (generation, run) = Signal(entry, JobIntent.Deleting);
        }
        finally { gate.Release(); }
        if (run is not null)
        {
            try { await run.Work.ConfigureAwait(false); }
            catch (Exception ex) { Trace.TraceWarning(ex.Message); }
        }
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generation != entry.GenerationId) return false;
            var state = entry.Progress.State;
            await Task.Run(() =>
            {
                var valid = true;
                try { paths.ValidateStored(state); }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                {
                    valid = false;
                }
                if (valid)
                {
                    File.Delete(state.PartialPath);
                    SafePathValidator.Release(state.Path, id);
                }
                if (state.IsAdaptive) AdaptiveStreamDownloadEngine.Cleanup(id);
                if (state.Media is not null) CleanupMedia(id);
            }).ConfigureAwait(false);
            await store.DeleteAsync(id).ConfigureAwait(false);
            entries.Remove(id);
            return true;
        }
        finally { gate.Release(); }
    }

    public async Task CloseAdmissionsAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        Task cancellation;
        Task[] replacements;
        try
        {
            cancellation = admissions.CancelAsync();
            replacements = entries.Values.Select(entry => entry.Replacement?.Task ?? Task.CompletedTask).ToArray();
        }
        finally { gate.Release(); }
        await cancellation.ConfigureAwait(false);
        await Task.WhenAll(replacements).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        lock (admissions) return new ValueTask(disposal ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            await CloseAdmissionsAsync().ConfigureAwait(false);
            await Task.WhenAll(workerLifetime.CancelAsync(), PauseAllAsync()).ConfigureAwait(false);
        }
        finally
        {
            await store.DisposeAsync().ConfigureAwait(false);
            admissions.Dispose();
            workerLifetime.Dispose();
        }
    }

    private async Task RunAsync(Entry entry, long generation, DownloadState state, CancellationToken token)
    {
        var durable = state;
        try
        {
            token.ThrowIfCancellationRequested();
            paths.ValidateStored(state);
            if (state.Media is null) ValidateDownloadUrl(state.Url);
            Directory.CreateDirectory(Path.GetDirectoryName(state.Path)!);
            void Report(DownloadProgress progress) => Publish(entry, progress, generation);
            async Task Checkpoint(DownloadState snapshot, bool critical)
            {
                if (critical)
                {
                    await store.SaveAsync(snapshot).ConfigureAwait(false);
                    durable = snapshot;
                }
                else
                    store.QueueCheckpoint(snapshot);
            }

            if (state.Finalization is not null)
            {
                var recovered = await RecoverFinalizationAsync(state, token).ConfigureAwait(false);
                if (recovered.Status == DownloadStatus.Completed ||
                    File.Exists(state.PartialPath) || File.Exists(state.Path) || Directory.Exists(state.Path))
                {
                    await Checkpoint(recovered, true).ConfigureAwait(false);
                    Report(new DownloadProgress(recovered));
                    if (recovered.Status == DownloadStatus.Completed)
                    {
                        entry.Headers = null;
                        SafePathValidator.Release(recovered.Path, recovered.Id);
                        if (state.IsAdaptive) CleanupAdaptive(state.Id);
                        if (state.Media is not null) CleanupMedia(state.Id);
                        await SupersedeAsync(recovered).ConfigureAwait(false);
                    }
                    return;
                }
                state = state with { Finalization = null, Segments = [] };
                await Checkpoint(state, true).ConfigureAwait(false);
            }
            var remote = state.Media is not null || state.VerifiedReplacementComplete || state.IsAdaptive || AdaptiveManifest.Matches(state.Url) ||
                state.Segments.Any(segment => segment.CurrentOffset != segment.StartOffset) ? null :
                await source.ProbeAsync(state.Url, entry.Headers, token).ConfigureAwait(false);
            if (state.Media is not null)
                state = await TransferMediaAsync(entry, state, Report, token).ConfigureAwait(false);
            else if (state.IsAdaptive || remote?.Adaptive == true || AdaptiveManifest.Matches(state.Url))
            {
                if (!state.IsAdaptive)
                {
                    var previousPath = state.Path;
                    state = ReserveAdaptivePath(state);
                    try { await Checkpoint(state, true).ConfigureAwait(false); }
                    catch
                    {
                        if (state.Path != previousPath) SafePathValidator.Release(state.Path, state.Id);
                        throw;
                    }
                    if (state.Path != previousPath) SafePathValidator.Release(previousPath, state.Id);
                    Report(new DownloadProgress(state));
                }
                state = await AdaptiveEngine.RunAsync(state, entry.Headers, globalBucket, Checkpoint,
                    Report, token).ConfigureAwait(false);
            }
            else if (!state.VerifiedReplacementComplete)
            {
                state = await TransferFileAsync(entry, state, remote, Checkpoint, Report, token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            var intent = await CreateFinalizationIntentAsync(state, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            state = state with { Status = DownloadStatus.Finalizing, Finalization = intent };
            await Checkpoint(state, true).ConfigureAwait(false);
            Report(new DownloadProgress(state));
            paths.ValidateStored(state);
            PromoteStagedFile(state);
            entry.Headers = null;
            state = state with { Status = DownloadStatus.Completed, Finalization = null,
                VerifiedReplacementComplete = false, CompletedUtc = DateTimeOffset.UtcNow };
            await Checkpoint(state, true).ConfigureAwait(false);
            await SupersedeAsync(state).ConfigureAwait(false);
            SafePathValidator.Release(state.Path, state.Id);
            Report(new DownloadProgress(state));
            if (state.IsAdaptive) CleanupAdaptive(state.Id);
            if (state.Media is not null) CleanupMedia(state.Id);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The joining command owns the lifecycle transition. The run contributes its last safe offsets.
            entry.NeedsCommit = true;
            Publish(entry, new DownloadProgress(durable with { Status = DownloadStatus.Paused }), generation);
        }
        catch (Exception ex) when (!durable.IsAdaptive && durable.BytesWritten > 0 && HttpDownloadSource.IsExpiredResponse(ex))
        {
            entry.Headers = null;
            await SaveOutcomeAsync(entry, generation, durable with
            {
                Status = DownloadStatus.LinkExpired, Error = "The server refused the saved link. Refresh the link to continue."
            }, durable.Finalization).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var outcome = durable.Status == DownloadStatus.Finalizing && !File.Exists(durable.PartialPath)
                ? await RecoverFinalizationAsync(durable).ConfigureAwait(false)
                : durable with
                {
                    Status = DownloadStatus.Failed,
                    TechnicalDetails = (ex as YtDlpCommandException)?.TechnicalDetails,
                    Error = durable.Status == DownloadStatus.Finalizing &&
                        (File.Exists(durable.Path) || Directory.Exists(durable.Path))
                        ? "Finalization conflict: the destination already exists." : DownloadStore.Redact(ex.Message)
                };
            await SaveOutcomeAsync(entry, generation, outcome, durable.Finalization).ConfigureAwait(false);
            if (outcome.Status == DownloadStatus.Completed) await SupersedeAsync(outcome).ConfigureAwait(false);
        }
    }

    private static void ValidateDownloadUrl(Uri url)
    {
        if (!url.IsAbsoluteUri || url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0)
            throw new ArgumentException("Enter an HTTP or HTTPS URL.");

        var host = url.IdnHost.TrimEnd('.');
        var firstPathSegment = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        var youtube = host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase);
        if ((youtube && firstPathSegment is "watch" or "shorts" or "live" or "embed") ||
            (host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase) && firstPathSegment is not null) ||
            (firstPathSegment == "embed" && (host.Equals("youtube-nocookie.com", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".youtube-nocookie.com", StringComparison.OrdinalIgnoreCase))))
            throw new NotSupportedException(
                "This is a YouTube playback page. Enter a direct media file or an HLS or DASH manifest URL.");
    }

    private async Task<DownloadState> TransferFileAsync(Entry entry, DownloadState state, RemoteFile? remote,
        Func<DownloadState, bool, Task> checkpoint, Action<DownloadProgress> report, CancellationToken token)
    {
        var reuse = state.Segments.Any(segment => segment.CurrentOffset != segment.StartOffset) &&
            CanResume(state);
        if (reuse)
        {
            // Revalidate even when every range was written before the last shutdown.
            remote ??= await source.ProbeAsync(state.Url, entry.Headers, token).ConfigureAwait(false);
            reuse = remote.SizeMatchesRevision(state) && (!state.SupportsRanges || remote.Ranges);
        }
        if (!reuse)
        {
            remote ??= await source.ProbeAsync(state.Url, entry.Headers, token).ConfigureAwait(false);
            state = Configure(state, remote);
        }
        var restarted = false;
        while (true)
        {
            if (!reuse)
            {
                await checkpoint(state, true).ConfigureAwait(false);
            }

            try
            {
                paths.ValidateStored(state);
                using var handle = File.OpenHandle(state.PartialPath, reuse ? FileMode.Open : FileMode.Create,
                    reuse && !state.SupportsRanges ? FileAccess.ReadWrite : FileAccess.Write, FileShare.None,
                    FileOptions.Asynchronous,
                    reuse ? 0 : state.Size.GetValueOrDefault());
                if (!reuse && state.Size is { } length)
                    RandomAccess.SetLength(handle, length);
                state = await TransferAsync(entry, state, handle, checkpoint, report, token)
                    .ConfigureAwait(false);
                break;
            }
            catch (RangeRejectedException) when (!restarted && !token.IsCancellationRequested)
            {
                remote = await source.ProbeAsync(state.Url, entry.Headers, token).ConfigureAwait(false);
                state = Configure(state, remote with { Ranges = false });
                reuse = false;
                restarted = true;
                report(new DownloadProgress(state));
            }
        }
        return state;
    }

    private static bool CanResume(DownloadState state) =>
        RemoteFile.StrongTag(state.ETag) is not null && HasValidExtents(state);

    private static bool HasValidExtents(DownloadState state)
    {
        if (state.Size is not > 0 ||
            state.Segments.Length == 0 || (!state.SupportsRanges && state.Segments.Length != 1) ||
            !File.Exists(state.PartialPath) || new FileInfo(state.PartialPath).Length != state.Size)
            return false;
        long next = 0;
        foreach (var segment in state.Segments)
        {
            if (segment.StartOffset != next || segment.EndOffset is not { } end ||
                end < next || end >= state.Size || segment.CurrentOffset < next || segment.CurrentOffset > end + 1)
                return false;
            next = end + 1;
        }
        return next == state.Size;
    }

    private DownloadState ReserveAdaptivePath(DownloadState state)
    {
        var target = Path.ChangeExtension(state.Path, ".mp4");
        if (state.Overwrite is not null && !target.Equals(state.Path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The download changed formats and cannot overwrite the confirmed file.");
        if (!target.Equals(state.Path, StringComparison.OrdinalIgnoreCase))
            target = paths.Reserve(Path.GetDirectoryName(target)!,
                Path.GetFileNameWithoutExtension(target) + " (" + state.Id.ToString("N")[..8] + ").mp4", state.Id);
        try { File.Delete(state.PartialPath); }
        catch
        {
            if (target != state.Path) SafePathValidator.Release(target, state.Id);
            throw;
        }
        return state with { IsAdaptive = true, Path = target, Size = null, Segments = [] };
    }

    private static void CleanupAdaptive(Guid id)
    {
        try { AdaptiveStreamDownloadEngine.Cleanup(id); }
        catch (IOException ex) { Trace.TraceWarning(ex.Message); }
        catch (UnauthorizedAccessException ex) { Trace.TraceWarning(ex.Message); }
    }

    private async Task SaveOutcomeAsync(Entry entry, long generation, DownloadState state, FinalizationIntent? intent)
    {
        try { await store.SaveAsync(state).ConfigureAwait(false); }
        catch (Exception ex)
        {
            entry.NeedsCommit = true;
            Publish(entry, new DownloadProgress(state with
            {
                Status = DownloadStatus.Failed, Finalization = intent, Error = "Could not save download state. " + ex.Message
            }), generation);
            throw;
        }
        Publish(entry, new DownloadProgress(state), generation);
    }

    private static async Task<FinalizationIntent> CreateFinalizationIntentAsync(DownloadState state, CancellationToken token)
    {
        await using var file = new FileStream(state.PartialPath, FileMode.Open, FileAccess.ReadWrite,
            FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length != state.Size)
            throw new IOException("The staged file length does not match the download.");
        file.Flush(flushToDisk: true);
        return new(state.PartialPath, file.Length, Convert.ToHexString(
            await SHA256.HashDataAsync(file, token).ConfigureAwait(false)));
    }

    private static async Task<DownloadState> RecoverFinalizationAsync(DownloadState state, CancellationToken token = default)
    {
        try
        {
            var intent = state.Finalization;
            if (intent is null || intent.StagedPath != state.PartialPath || intent.ExpectedLength != state.Size)
                throw new IOException("The interrupted finalization has no verifiable staged file record.");
            var hasStagedFile = File.Exists(intent.StagedPath);
            var hasDestination = File.Exists(state.Path);
            if (Directory.Exists(state.Path) || (hasStagedFile && hasDestination && state.Overwrite is null))
                throw new IOException("Finalization conflict: the destination already exists.");
            if (!hasStagedFile && !hasDestination)
                throw new IOException("Finalization could not recover the missing staged file. Retry the download.");
            var matches = await MatchesFinalizationAsync(hasStagedFile ? intent.StagedPath : state.Path, intent, token)
                .ConfigureAwait(false);
            if (!matches)
                throw new IOException(hasStagedFile ? "The staged file no longer matches its finalization record."
                    : "Finalization conflict: the destination does not match the staged file fingerprint.");
            token.ThrowIfCancellationRequested();
            if (hasStagedFile) PromoteStagedFile(state);
            return state with { Status = DownloadStatus.Completed, Error = null, Finalization = null,
                VerifiedReplacementComplete = false,
                CompletedUtc = DateTimeOffset.UtcNow };
        }
        catch (IOException ex)
        {
            return state with { Status = DownloadStatus.Failed, Error = ex.Message };
        }
        catch (UnauthorizedAccessException ex)
        {
            return state with { Status = DownloadStatus.Failed, Error = ex.Message };
        }
    }

    private static async Task<bool> MatchesFinalizationAsync(string path, FinalizationIntent intent, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return file.Length == intent.ExpectedLength && string.Equals(intent.Sha256,
            Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)), StringComparison.OrdinalIgnoreCase);
    }

    private static DownloadState Configure(DownloadState state, RemoteFile remote)
    {
        var ranged = remote.Ranges && remote.Length is > 0 && RemoteFile.StrongTag(remote.ETag) is not null;
        var count = ranged ? (int)Math.Min(state.SegmentCount, remote.Length!.Value) : 1;
        var size = remote.Length.GetValueOrDefault();
        var segments = new SegmentProgress[count];
        long start = 0;
        for (var index = 0; index < count; index++)
        {
            var length = size / count + (index < size % count ? 1 : 0);
            segments[index] = new SegmentProgress(start, start, remote.Length is null ? null : start + length - 1);
            start += length;
        }
        return state with
        {
            Size = remote.Length, SupportsRanges = ranged, ETag = remote.ETag,
            LastModified = remote.LastModified, Segments = segments, ResourceKey = RemoteFile.KeyFor(remote.EffectiveUrl)
        };
    }

    private async Task<DownloadState> TransferAsync(Entry entry, DownloadState state, SafeFileHandle handle,
        Func<DownloadState, bool, Task> checkpoint, Action<DownloadProgress> report, CancellationToken token)
    {
        var segments = state.Segments.Select(segment => new Segment(segment)).ToArray();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var localBucket = new TokenBucket { Rate = state.BytesPerSecond };
        var previous = state.BytesWritten;
        var sample = Stopwatch.GetTimestamp();
        var lastSave = sample;
        double speed = 0;

        DownloadState Snapshot() => state with { Segments = segments.Select(segment => segment.Snapshot()).ToArray() };

        Task SaveAsync(DownloadState snapshot, bool critical)
        {
            RandomAccess.FlushToDisk(handle);
            return checkpoint(snapshot, critical);
        }

        async Task WorkerAsync(Segment segment)
        {
            var attempted = false;
            try
            {
                await HttpDownloadSource.RetrySegmentAsync(() =>
                {
                    if (attempted && !state.SupportsRanges) segment.Reset();
                    attempted = true;
                    return CopyAsync(state, segment, handle, localBucket, entry.Headers, stop.Token);
                }, stop.Token).ConfigureAwait(false);
            }
            catch
            {
                stop.Cancel();
                throw;
            }
        }

        report(new DownloadProgress(state));
        var workers = Task.WhenAll(segments.Select(WorkerAsync));
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(350));
        try
        {
            while (!workers.IsCompleted)
            {
                var tick = timer.WaitForNextTickAsync().AsTask();
                if (await Task.WhenAny(workers, tick).ConfigureAwait(false) == workers)
                    break;

                var snapshot = Snapshot();
                var now = Stopwatch.GetTimestamp();
                var elapsed = Stopwatch.GetElapsedTime(sample, now).TotalSeconds;
                var instant = (snapshot.BytesWritten - previous) / elapsed;
                speed += (instant - speed) * (1 - Math.Exp(-elapsed / 2));
                previous = snapshot.BytesWritten;
                sample = now;
                if (Stopwatch.GetElapsedTime(lastSave, now).TotalSeconds >= 2)
                {
                    await SaveAsync(snapshot, false).ConfigureAwait(false);
                    lastSave = now;
                }
                var seconds = snapshot.Size is { } size && speed > 0 ? (size - previous) / speed : -1;
                var eta = seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds
                    ? TimeSpan.FromSeconds(seconds) : (TimeSpan?)null;
                report(new DownloadProgress(snapshot, speed, eta));
            }

            await workers.ConfigureAwait(false);
            var completed = Snapshot();
            var written = completed.BytesWritten;
            if (completed.Size is { } expected && written != expected)
                throw new IOException("The downloaded file length did not match the response.");
            RandomAccess.SetLength(handle, written);
            completed = completed with { Size = written };
            await SaveAsync(completed, true).ConfigureAwait(false);
            return completed;
        }
        catch
        {
            stop.Cancel();
            try { await workers.ConfigureAwait(false); }
            catch (Exception) { /* All writes must finish before checkpointing or closing the file. */ }
            var expired = workers.Exception?.Flatten().InnerExceptions.FirstOrDefault(HttpDownloadSource.IsExpiredResponse);
            if (expired is not null && !token.IsCancellationRequested)
            {
                await SaveAsync(Snapshot(), true).ConfigureAwait(false);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(expired);
            }
            if (workers.Exception?.Flatten().InnerExceptions.Any(error => error is RangeRejectedException) == true &&
                !token.IsCancellationRequested)
                throw new RangeRejectedException();
            await SaveAsync(Snapshot(), true).ConfigureAwait(false);
            throw;
        }
    }

    private async Task CopyAsync(DownloadState state, Segment segment, SafeFileHandle handle,
        TokenBucket localBucket, DownloadHeaders? headers, CancellationToken token)
    {
        var interval = segment.Snapshot();
        var offset = interval.CurrentOffset;
        if (state.SupportsRanges && offset > interval.EndOffset)
            return;

        using var response = await source.OpenAsync(state, interval, headers, token).ConfigureAwait(false);
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            if (!state.SupportsRanges && offset > 0)
                await VerifySavedPrefixAsync(stream, handle, buffer, offset, localBucket, token).ConfigureAwait(false);
            while (true)
            {
                var remaining = interval.EndOffset is { } end ? end - offset + 1 : long.MaxValue;
                if (remaining == 0)
                {
                    if (await source.ReadBodyAsync(stream, buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
                        throw new IOException("The server sent more bytes than expected.");
                    break;
                }
                var requested = (int)Math.Min(buffer.Length, remaining);
                var rate = GlobalBytesPerSecond;
                if (localBucket.Rate > 0)
                    rate = rate == 0 ? localBucket.Rate : Math.Min(rate, localBucket.Rate);
                if (rate > 0)
                    requested = (int)Math.Min(requested, Math.Max(1, rate / 8));
                var count = await source.ReadBodyAsync(stream, buffer.AsMemory(0, requested), token).ConfigureAwait(false);
                if (count == 0)
                {
                    if (interval.EndOffset is not null)
                        throw new TransientBodyException("The connection closed before all expected bytes arrived.");
                    break;
                }

                if (count == remaining && await source.ReadBodyAsync(stream, new byte[1], token)
                    .ConfigureAwait(false) != 0)
                    throw new IOException("The server sent more bytes than expected.");

                await localBucket.WaitAsync(count, token).ConfigureAwait(false);
                await globalBucket.WaitAsync(count, token).ConfigureAwait(false);
                await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, count), offset, token).ConfigureAwait(false);
                offset += count;
                segment.Advance(count);
                if (count == remaining)
                    break;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private async Task VerifySavedPrefixAsync(Stream stream, SafeFileHandle handle, byte[] networkBuffer,
        long length, TokenBucket localBucket, CancellationToken token)
    {
        var diskBuffer = ArrayPool<byte>.Shared.Rent(networkBuffer.Length);
        try
        {
            for (long position = 0; position < length;)
            {
                var requested = (int)Math.Min(networkBuffer.Length, length - position);
                var received = await source.ReadBodyAsync(stream, networkBuffer.AsMemory(0, requested), token).ConfigureAwait(false);
                if (received == 0)
                    throw new RangeRejectedException();
                await localBucket.WaitAsync(received, token).ConfigureAwait(false);
                await globalBucket.WaitAsync(received, token).ConfigureAwait(false);
                var read = await RandomAccess.ReadAsync(handle, diskBuffer.AsMemory(0, received), position, token)
                    .ConfigureAwait(false);
                if (read != received || !diskBuffer.AsSpan(0, read).SequenceEqual(networkBuffer.AsSpan(0, received)))
                    throw new RangeRejectedException();
                position += received;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(diskBuffer); }
    }

    private void Publish(Entry entry, DownloadProgress progress, long? generation = null)
    {
        Volatile.Write(ref entry.Progress, progress);
        if (generation is { } expected && expected != Volatile.Read(ref entry.GenerationId))
            return;
        if (ProgressChanged is not { } listeners)
            return;
        foreach (Action<DownloadProgress> listener in listeners.GetInvocationList())
        {
            try
            {
                listener(Copy(progress));
            }
            catch (Exception ex) { Trace.TraceError(ex.ToString()); }
        }
    }

    private static DownloadProgress Copy(DownloadProgress progress) => progress with
    {
        State = progress.State with
        {
            Segments = (SegmentProgress[])progress.State.Segments.Clone(),
            Adaptive = progress.State.Adaptive is { } media ? media with { Completed = new(media.Completed) } : null
        }
    };

}

