using System.Diagnostics;

namespace DownloadManager.Core;

public sealed class DuplicateDownloadException(DownloadState existing, bool canOverwrite)
    : IOException("A matching download already exists.")
{
    public DownloadState Existing { get; } = existing;
    public bool CanOverwrite { get; } = canOverwrite;
}

public sealed record BatchDownloadPreview(Uri Url, string FileName, long? Size, MediaSelection? Media,
    DownloadState? Duplicate, bool CanOverwrite, string? Error = null);

public sealed partial class DownloadEngine
{
    public async Task<MediaMetadata> InspectMediaAsync(Uri url, DownloadHeaders? headers, CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, admissions.Token);
        return await MediaExtractor.ProbeAsync(url, headers, linked.Token).ConfigureAwait(false);
    }

    public async Task<BatchDownloadPreview> PreviewDownloadAsync(Uri url, string directory, CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, admissions.Token);
        token = linked.Token;
        directory = paths.DirectoryPath(directory);
        BatchUrlGenerator.ParseUrl(url.AbsoluteUri);
        MediaSelection? media = null;
        var suggested = SafePathValidator.SuggestedName(Uri.UnescapeDataString(url.Segments.LastOrDefault() ?? ""));
        var name = suggested;
        long? size = null;
        try
        {
            if (YtDlpService.IsKnownMediaPage(url))
            {
                var info = await MediaExtractor.ProbeAsync(url, token: token).ConfigureAwait(false);
                name = Path.ChangeExtension(SafePathValidator.SuggestedName(info.Title), ".mp4");
                media = new("bv*+ba/b", MediaOutput.Mp4, info.Title);
            }
            else
            {
                var remote = await source.ProbeAsync(url, null, token).ConfigureAwait(false);
                name = SafePathValidator.SuggestedName(remote.Name ?? suggested);
                size = remote.Adaptive ? null : remote.Length;
                if (remote.Adaptive) name = Path.ChangeExtension(name, ".mp4");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException)
        {
            return new(url, name, null, null, null, false, DownloadStore.Redact(ex.Message));
        }
        await LoadAsync(token).ConfigureAwait(false);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var duplicate = FindDuplicate(url, directory, name, size, media);
            return new(url, name, size, media, duplicate, duplicate is not null && CanOverwrite(duplicate));
        }
        finally { gate.Release(); }
    }

    private DownloadState? FindDuplicate(Uri url, string directory, string name, long? expectedSize, MediaSelection? media)
    {
        var key = BatchUrlGenerator.Normalize(url);
        var destination = paths.Destination(directory, name);
        var candidates = entries.Values.Select(item => item.Progress.State)
            .Where(job => job.Status != DownloadStatus.Superseded && job.Url.IsAbsoluteUri).ToArray();
        return candidates.Where(job => BatchUrlGenerator.Normalize(job.Url) == key)
            .OrderByDescending(job => job.Media?.Selector == media?.Selector && job.Media?.Output == media?.Output)
            .ThenByDescending(job => job.QueuedUtc).FirstOrDefault()
            ?? candidates.FirstOrDefault(job => expectedSize is > 0 && expectedSize == (job.ExpectedSize ?? job.Size) &&
                (string.Equals(job.Path, destination, StringComparison.OrdinalIgnoreCase) ||
                 (string.Equals(Path.GetDirectoryName(job.Path), directory, StringComparison.OrdinalIgnoreCase) &&
                  string.Equals(job.OriginalFileName, name, StringComparison.OrdinalIgnoreCase))));
    }

    private static bool CanOverwrite(DownloadState duplicate) =>
        duplicate.Status == DownloadStatus.Completed && File.Exists(duplicate.Path);

    public async Task<bool> UseExistingForTakeoverAsync(string requestId, Guid id)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return !admissions.IsCancellationRequested && entries.TryGetValue(id, out var entry) &&
                entry.Intent != JobIntent.Deleting && entry.Progress.State.Status != DownloadStatus.Superseded &&
                await store.AttachTakeoverAsync(requestId, id).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private static void PromoteStagedFile(DownloadState state)
    {
        if (state.Overwrite is not { } original)
        {
            File.Move(state.PartialPath, state.Path);
            return;
        }
        SafePathValidator.ValidateFile(state.Path);
        var file = new FileInfo(state.Path);
        if (!file.Exists || file.Length != original.Length || file.CreationTimeUtc != original.CreationUtc ||
            file.LastWriteTimeUtc != original.LastWriteUtc)
            throw new IOException("Finalization conflict: the file approved for overwrite changed.");
        File.Replace(state.PartialPath, state.Path, null);
    }

    private async Task SupersedeAsync(DownloadState state)
    {
        if (state.Overwrite is null) return;
        await gate.WaitAsync().ConfigureAwait(false);
        try { Supersede(state, notify: true); }
        finally { gate.Release(); }
    }

    private void Supersede(DownloadState state, bool notify)
    {
        if (state.Overwrite is not { } original || !entries.TryGetValue(original.DownloadId, out var old) ||
            old.Progress.State.Status != DownloadStatus.Completed) return;
        var progress = new DownloadProgress(old.Progress.State with { Status = DownloadStatus.Superseded });
        if (notify) Publish(old, progress);
        else old.Progress = progress;
    }

    private async Task<DownloadState> TransferMediaAsync(Entry entry, DownloadState state,
        Action<DownloadProgress> report, CancellationToken token)
    {
        var rate = state.BytesPerSecond;
        if (GlobalBytesPerSecond > 0)
            rate = rate == 0 ? GlobalBytesPerSecond : Math.Min(rate, GlobalBytesPerSecond);
        var output = await MediaExtractor.DownloadAsync(state, entry.Headers, rate, progress =>
        {
            var live = state with { Size = state.ExpectedSize, Segments = progress.Downloaded is { } bytes
                ? [new SegmentProgress(0, bytes, null)] : [] };
            report(new DownloadProgress(live, progress.BytesPerSecond ?? 0, progress.Eta, progress.Percent));
        }, token).ConfigureAwait(false);
        paths.ValidateStored(state);
        await using var source = File.OpenRead(output);
        await using var target = new FileStream(state.PartialPath, FileMode.Create, FileAccess.Write, FileShare.None,
            128 * 1024, FileOptions.Asynchronous);
        await source.CopyToAsync(target, token).ConfigureAwait(false);
        target.Flush(flushToDisk: true);
        return state with { Size = target.Length, Segments = [new SegmentProgress(0, target.Length, target.Length - 1)] };
    }

    private static void CleanupMedia(Guid id)
    {
        try { YtDlpService.Cleanup(id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not clean media staging: {0}", DownloadStore.Redact(ex.Message));
        }
    }
}
