using System.Buffers;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace DownloadManager.Core;

public sealed class DownloadEngine(HttpClient client, string databasePath)
{
    private sealed class Entry(DownloadState state, DownloadHeaders? headers = null)
    {
        public DownloadProgress Progress = new(state);
        public CancellationTokenSource? Stop;
        public Task? Work;
        public DownloadHeaders? Headers = headers;
    }

    private sealed class Segment(SegmentProgress initial)
    {
        private long offset = initial.CurrentOffset;
        public SegmentProgress Snapshot() => initial with { CurrentOffset = Interlocked.Read(ref offset) };
        public void Advance(int count) => Interlocked.Add(ref offset, count);
    }

    private readonly HttpDownloadSource source = new(client);
    private readonly FfmpegMuxerService muxer = new();
    private AdaptiveStreamDownloadEngine AdaptiveEngine => new(source, muxer);
    private readonly DownloadStore store = new(databasePath);
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<Guid, Entry> entries = [];
    private readonly TokenBucket globalBucket = new();
    private bool initialized;

    public string? FfmpegPath { get => muxer.ConfiguredPath; set => muxer.ConfiguredPath = value; }

    public async Task<StreamQuality[]> InspectStreamAsync(Uri url, DownloadHeaders? headers = null,
        CancellationToken token = default)
    {
        if (!url.IsAbsoluteUri || url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0)
            throw new ArgumentException("Enter an HTTP or HTTPS URL.");
        if (!AdaptiveManifest.Matches(url) &&
            !(await source.ProbeAsync(url, headers, token).ConfigureAwait(false)).Adaptive)
            return [];
        return (await AdaptiveEngine.InspectAsync(url, headers, token).ConfigureAwait(false))
            .Select(item => item.Quality).OrderByDescending(item => item.Height)
            .ThenByDescending(item => item.Bandwidth).ToArray();
    }

    public long GlobalBytesPerSecond { get => globalBucket.Rate; set => globalBucket.Rate = value; }
    public event Action<DownloadProgress>? ProgressChanged;

    public async Task<DownloadProgress[]> LoadAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!initialized)
            {
                foreach (var saved in await Task.Run(store.Load, token).ConfigureAwait(false))
                {
                    var recovered = saved.Status switch
                    {
                        DownloadStatus.Downloading or DownloadStatus.Merging => saved with { Status = DownloadStatus.Paused },
                        DownloadStatus.Finalizing => RecoverFinalization(saved),
                        _ => saved
                    };
                    if (recovered != saved)
                        await Task.Run(() => store.Save(recovered)).ConfigureAwait(false);
                    if (recovered is { Status: DownloadStatus.Completed, IsAdaptive: true })
                        CleanupAdaptive(recovered.Id);
                    entries[saved.Id] = new Entry(recovered);
                }
                initialized = true;
            }
            return entries.Values.Select(entry => Copy(Volatile.Read(ref entry.Progress))).ToArray();
        }
        finally { gate.Release(); }
    }

    public async Task<DownloadState> AddAsync(DownloadRequest request, CancellationToken token = default)
    {
        if (!request.Url.IsAbsoluteUri || request.Url.Scheme is not ("http" or "https") || request.Url.UserInfo.Length != 0)
            throw new ArgumentException("Enter an HTTP or HTTPS URL.");
        ArgumentOutOfRangeException.ThrowIfLessThan(request.SegmentCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(request.SegmentCount, 32);
        ArgumentOutOfRangeException.ThrowIfNegative(request.BytesPerSecond);
        var directory = Path.GetFullPath(request.Directory);
        await LoadAsync(token).ConfigureAwait(false);

        RemoteFile? remote = null;
        if (!AdaptiveManifest.Matches(request.Url) && request.QualityId is null)
        {
            try { remote = await source.ProbeAsync(request.Url, request.Headers, token).ConfigureAwait(false); }
            catch (HttpRequestException) { token.ThrowIfCancellationRequested(); }
        }

        var adaptive = request.QualityId is not null || AdaptiveManifest.Matches(request.Url) || remote?.Adaptive == true;
        var suggested = remote?.Name ?? Uri.UnescapeDataString(request.Url.Segments.LastOrDefault() ?? "");
        var name = string.IsNullOrWhiteSpace(request.FileName) ? SafeFileName(suggested) : request.FileName.Trim();
        if (name != SafeFileName(name))
            throw new ArgumentException("Enter a valid file name without a directory.");

        if (adaptive)
            name = Path.ChangeExtension(name, ".mp4");

        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var id = Guid.NewGuid();
            var destination = Path.Combine(directory, name);
            for (var suffix = 1; File.Exists(destination) || Directory.Exists(destination) ||
                entries.Values.Any(entry => string.Equals(entry.Progress.State.Path, destination,
                    StringComparison.OrdinalIgnoreCase)); suffix++)
            {
                destination = Path.Combine(directory, Path.GetFileNameWithoutExtension(name) + " (" + suffix + ")" +
                    Path.GetExtension(name));
            }

            var state = new DownloadState(id, request.Url, destination, request.SegmentCount, request.BytesPerSecond,
                adaptive ? null : remote?.Length, false, null, null, DownloadStatus.Queued, null, [],
                IsAdaptive: adaptive, QualityId: request.QualityId);
            await Task.Run(() => store.Save(state)).ConfigureAwait(false);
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
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!entries.TryGetValue(id, out var entry) || entry.Work is { IsCompleted: false } ||
                entry.Progress.State.Status is DownloadStatus.Completed or DownloadStatus.Finalizing)
                return;
            entry.Stop?.Dispose();
            var stop = new CancellationTokenSource();
            var state = entry.Progress.State with
            {
                Status = DownloadStatus.Downloading, LastTry = DateTimeOffset.UtcNow, Error = null
            };
            await Task.Run(() => store.Save(state)).ConfigureAwait(false);
            entry.Stop = stop;
            Publish(entry, new DownloadProgress(state));
            entry.Work = Task.Run(() => RunAsync(entry, state, stop.Token));
        }
        finally { gate.Release(); }
    }

    public async Task PauseAsync(Guid id, CancellationToken token = default)
    {
        await LoadAsync(token).ConfigureAwait(false);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (entries.TryGetValue(id, out var entry))
            {
                entry.Stop?.Cancel();
                if (entry.Work is { } work)
                    await work.ConfigureAwait(false);
            }
        }
        finally { gate.Release(); }
    }

    public async Task PauseAllAsync(CancellationToken token = default)
    {
        await LoadAsync(token).ConfigureAwait(false);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            foreach (var entry in entries.Values)
                entry.Stop?.Cancel();
            await Task.WhenAll(entries.Values.Select(entry => entry.Work ?? Task.CompletedTask)).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public async Task DeleteAsync(Guid id, CancellationToken token = default)
    {
        await LoadAsync(token).ConfigureAwait(false);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!entries.TryGetValue(id, out var entry))
                return;
            entry.Stop?.Cancel();
            if (entry.Work is { } work)
                await work.ConfigureAwait(false);
            var state = entry.Progress.State;
            await Task.Run(() =>
            {
                File.Delete(state.PartialPath);
                if (state.IsAdaptive) AdaptiveStreamDownloadEngine.Cleanup(id);
                store.Delete(id);
            }).ConfigureAwait(false);
            entries.Remove(id);
            entry.Stop?.Dispose();
        }
        finally { gate.Release(); }
    }

    private async Task RunAsync(Entry entry, DownloadState state, CancellationToken token)
    {
        var durable = state;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(state.Path)!);
            void Checkpoint(DownloadState snapshot)
            {
                store.Save(snapshot);
                durable = snapshot;
            }

            var remote = state.IsAdaptive || AdaptiveManifest.Matches(state.Url) ? null :
                await source.ProbeAsync(state.Url, entry.Headers, token).ConfigureAwait(false);
            if (state.IsAdaptive || remote?.Adaptive == true || AdaptiveManifest.Matches(state.Url))
            {
                if (!state.IsAdaptive)
                {
                    state = ReserveAdaptivePath(entry, state);
                    Checkpoint(state);
                }
                state = await AdaptiveEngine.RunAsync(state, entry.Headers, globalBucket, Checkpoint,
                    progress => Publish(entry, progress), token).ConfigureAwait(false);
            }
            else
            {
                state = await TransferFileAsync(entry, state, remote!, Checkpoint, token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            state = state with { Status = DownloadStatus.Finalizing };
            store.Save(state);
            durable = state;
            File.Move(state.PartialPath, state.Path);
            entry.Headers = null;
            state = state with { Status = DownloadStatus.Completed };
            store.Save(state);
            Publish(entry, new DownloadProgress(state));
            if (state.IsAdaptive) CleanupAdaptive(state.Id);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            SaveOutcome(entry, durable with { Status = DownloadStatus.Paused });
        }
        catch (Exception ex)
        {
            var outcome = durable.Status == DownloadStatus.Finalizing && !File.Exists(durable.PartialPath)
                ? RecoverFinalization(durable)
                : durable with { Status = DownloadStatus.Failed, Error = ex.Message };
            SaveOutcome(entry, outcome);
        }
    }

    private async Task<DownloadState> TransferFileAsync(Entry entry, DownloadState state, RemoteFile remote,
        Action<DownloadState> checkpoint, CancellationToken token)
    {
        var previous = new RemoteFile(state.Size, state.SupportsRanges, state.ETag, state.LastModified, null);
        var reuse = state.SupportsRanges && remote.Ranges && previous.Validator is { } validator &&
            validator.Equals(remote.Validator) && state.Size == remote.Length && File.Exists(state.PartialPath) &&
            new FileInfo(state.PartialPath).Length == state.Size;

        state = reuse ? state : Configure(state, remote);
        while (true)
        {
            if (!reuse)
            {
                checkpoint(state);
            }

            try
            {
                using var handle = File.OpenHandle(state.PartialPath, reuse ? FileMode.Open : FileMode.Create,
                    FileAccess.Write, FileShare.None, FileOptions.Asynchronous,
                    reuse ? 0 : state.Size.GetValueOrDefault());
                if (!reuse && state.Size is { } length)
                    RandomAccess.SetLength(handle, length);
                state = await TransferAsync(entry, state, handle, checkpoint, token)
                    .ConfigureAwait(false);
                break;
            }
            catch (RangeRejectedException) when (state.SupportsRanges && !token.IsCancellationRequested)
            {
                remote = await source.ProbeAsync(state.Url, entry.Headers, token).ConfigureAwait(false);
                state = Configure(state, remote with { Ranges = false });
                reuse = false;
                Publish(entry, new DownloadProgress(state));
            }
        }
        return state;
    }

    private DownloadState ReserveAdaptivePath(Entry entry, DownloadState state)
    {
        // Pause holds the operation gate until the worker exits, so a worker must not acquire it.
        var target = Path.ChangeExtension(state.Path, ".mp4");
        if (!target.Equals(state.Path, StringComparison.OrdinalIgnoreCase))
            target = Path.Combine(Path.GetDirectoryName(target)!,
                Path.GetFileNameWithoutExtension(target) + " (" + state.Id.ToString("N")[..8] + ").mp4");
        File.Delete(state.PartialPath);
        var updated = state with { IsAdaptive = true, Path = target, Size = null, Segments = [] };
        Publish(entry, new DownloadProgress(updated));
        return updated;
    }

    private static void CleanupAdaptive(Guid id)
    {
        try { AdaptiveStreamDownloadEngine.Cleanup(id); }
        catch (IOException ex) { Trace.TraceWarning(ex.Message); }
        catch (UnauthorizedAccessException ex) { Trace.TraceWarning(ex.Message); }
    }

    private void SaveOutcome(Entry entry, DownloadState state)
    {
        try { store.Save(state); }
        catch (Exception ex)
        {
            state = state with { Status = DownloadStatus.Failed, Error = "Could not save download state. " + ex.Message };
        }
        Publish(entry, new DownloadProgress(state));
    }

    private static DownloadState RecoverFinalization(DownloadState state)
    {
        try
        {
            if (File.Exists(state.PartialPath))
                File.Move(state.PartialPath, state.Path);
            if (File.Exists(state.Path) && new FileInfo(state.Path).Length == state.Size)
                return state with { Status = DownloadStatus.Completed, Error = null };
            throw new IOException("The completed file could not be found.");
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

    private static DownloadState Configure(DownloadState state, RemoteFile remote)
    {
        var ranged = remote.Ranges && remote.Length is > 0;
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
            LastModified = remote.LastModified, Segments = segments
        };
    }

    private async Task<DownloadState> TransferAsync(Entry entry, DownloadState state, SafeFileHandle handle,
        Action<DownloadState> checkpoint, CancellationToken token)
    {
        var segments = state.Segments.Select(segment => new Segment(segment)).ToArray();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var localBucket = new TokenBucket { Rate = state.BytesPerSecond };
        var previous = state.BytesWritten;
        var sample = Stopwatch.GetTimestamp();
        var lastSave = sample;
        double speed = 0;

        DownloadState Snapshot() => state with { Segments = segments.Select(segment => segment.Snapshot()).ToArray() };

        void Save(DownloadState snapshot)
        {
            RandomAccess.FlushToDisk(handle);
            store.Save(snapshot);
            checkpoint(snapshot);
        }

        async Task WorkerAsync(Segment segment)
        {
            try { await CopyAsync(state, segment, handle, localBucket, entry.Headers, stop.Token).ConfigureAwait(false); }
            catch
            {
                stop.Cancel();
                throw;
            }
        }

        Publish(entry, new DownloadProgress(state));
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
                    Save(snapshot);
                    lastSave = now;
                }
                var seconds = snapshot.Size is { } size && speed > 0 ? (size - previous) / speed : -1;
                var eta = seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds
                    ? TimeSpan.FromSeconds(seconds) : (TimeSpan?)null;
                Publish(entry, new DownloadProgress(snapshot, speed, eta));
            }

            await workers.ConfigureAwait(false);
            var completed = Snapshot();
            var written = completed.BytesWritten;
            if (completed.Size is { } expected && written != expected)
                throw new IOException("The downloaded file length did not match the response.");
            RandomAccess.SetLength(handle, written);
            completed = completed with { Size = written };
            Save(completed);
            return completed;
        }
        catch
        {
            stop.Cancel();
            try { await workers.ConfigureAwait(false); }
            catch (Exception) { /* All writes must finish before checkpointing or closing the file. */ }
            if (workers.Exception?.Flatten().InnerExceptions.Any(error => error is RangeRejectedException) == true &&
                !token.IsCancellationRequested)
                throw new RangeRejectedException();
            Save(Snapshot());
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
            while (true)
            {
                var remaining = interval.EndOffset is { } end ? end - offset + 1 : long.MaxValue;
                if (remaining == 0)
                {
                    if (await stream.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
                        throw new IOException("The server sent more bytes than expected.");
                    break;
                }
                var requested = (int)Math.Min(buffer.Length, remaining);
                var rate = GlobalBytesPerSecond;
                if (localBucket.Rate > 0)
                    rate = rate == 0 ? localBucket.Rate : Math.Min(rate, localBucket.Rate);
                if (rate > 0)
                    requested = (int)Math.Min(requested, Math.Max(1, rate / 8));
                var count = await stream.ReadAsync(buffer.AsMemory(0, requested), token).ConfigureAwait(false);
                if (count == 0)
                {
                    if (interval.EndOffset is not null)
                        throw new IOException("The connection closed before all expected bytes arrived.");
                    break;
                }

                if (count == remaining && await stream.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0)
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

    private void Publish(Entry entry, DownloadProgress progress)
    {
        Volatile.Write(ref entry.Progress, progress);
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

    private static string SafeFileName(string value)
    {
        const string reserved = "<>:\"/\\|?*";
        var name = new string(value.Select(character => char.IsControl(character) || reserved.Contains(character)
            ? '_' : character).ToArray()).Trim().TrimEnd('.');
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
            (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
                "123456789¹²³".Contains(stem[3])))
            name = "_" + name;
        return string.IsNullOrEmpty(name) ? "download" : name;
    }
}

