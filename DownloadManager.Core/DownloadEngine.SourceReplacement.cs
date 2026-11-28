using Microsoft.Win32.SafeHandles;

namespace DownloadManager.Core;

public sealed class SourceConfirmationRequiredException()
    : IOException("The replacement has the same size but its strong ETag is missing or different.");

public sealed partial class DownloadEngine
{
    public Task<bool> ReplaceDownloadSourceAsync(Guid downloadId, string newUrl, DownloadRequestHeaders newHeaders) =>
        ReplaceDownloadSourceAsync(downloadId, newUrl, (DownloadHeaders)newHeaders);

    public async Task<bool> ReplaceDownloadSourceAsync(Guid downloadId, string newUrl, DownloadHeaders? newHeaders,
        bool confirmUnmatchedIdentity = false, bool resume = true, string? takeoverId = null,
        CancellationToken token = default)
    {
        if (!Uri.TryCreate(newUrl, UriKind.Absolute, out var url))
            throw new ArgumentException("Enter a complete HTTP or HTTPS URL.", nameof(newUrl));
        ValidateDownloadUrl(url);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, admissions.Token);
        token = operation.Token;
        await LoadAsync(token).ConfigureAwait(false);

        Entry entry;
        DownloadState original;
        long generation;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!entries.TryGetValue(downloadId, out entry!) || entry.Replacement is not null ||
                entry.Intent == JobIntent.Deleting ||
                entry.Progress.State.Status is not (DownloadStatus.Paused or DownloadStatus.LinkExpired) ||
                entry.Progress.State.IsAdaptive || entry.Progress.State.Media is not null || entry.Progress.State.Finalization is not null)
                return false;
            original = entry.Progress.State;
            generation = entry.GenerationId;
            entry.Replacement = completion;
        }
        finally { gate.Release(); }

        try
        {
            if (entry.Run is { } prior) await prior.Work.WaitAsync(token).ConfigureAwait(false);
            paths.ValidateStored(original);
            var remote = await source.ProbeAsync(url, newHeaders, token).ConfigureAwait(false);
            if (remote.Adaptive || remote.Length is not { } size ||
                (original.Size is { } expected && size != expected))
                throw new IOException("The replacement does not report the expected file size.");
            var updated = original with { Url = url, Status = DownloadStatus.Paused, Error = null };
            if (original.BytesWritten == 0)
                updated = Configure(updated, remote);
            else
            {
                if (!HasValidExtents(original))
                    throw new IOException("The saved byte ranges or staged file cannot be verified.");
                var tag = RemoteFile.StrongTag(remote.ETag);
                var equal = tag is not null && tag.Equals(RemoteFile.StrongTag(original.ETag));
                if (!equal && !confirmUnmatchedIdentity) throw new SourceConfirmationRequiredException();
                var key = RemoteFile.KeyFor(remote.EffectiveUrl);
                updated = updated with { ETag = remote.ETag, LastModified = remote.LastModified, ResourceKey = key };
                if (remote.Ranges && tag is not null)
                {
                    updated = updated with { SupportsRanges = true, VerifiedReplacementComplete = false };
                    if (!equal || key != original.ResourceKey)
                        await VerifyReplacementAsync(updated, newHeaders, fillGaps: false, token).ConfigureAwait(false);
                }
                else
                {
                    await VerifyReplacementAsync(updated with { SupportsRanges = false }, newHeaders, fillGaps: true, token)
                        .ConfigureAwait(false);
                    updated = updated with
                    {
                        SupportsRanges = false, VerifiedReplacementComplete = true,
                        Segments = [new SegmentProgress(0, size, size - 1)]
                    };
                }
            }

            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (generation != entry.GenerationId || !await store.ReplaceSourceAsync(updated, newHeaders, takeoverId)
                        .ConfigureAwait(false))
                    return false;
                entry.Headers = newHeaders;
                entry.NeedsCommit = false;
                Publish(entry, new DownloadProgress(updated));
            }
            finally { gate.Release(); }
        }
        finally
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try { entry.Replacement = null; }
            finally
            {
                gate.Release();
                completion.TrySetResult();
            }
        }
        if (resume) await ResumeAsync(downloadId, token).ConfigureAwait(false);
        return true;
    }

    private async Task VerifyReplacementAsync(DownloadState state, DownloadHeaders? headers, bool fillGaps, CancellationToken token)
    {
        using var file = File.OpenHandle(state.PartialPath, FileMode.Open,
            fillGaps ? FileAccess.ReadWrite : FileAccess.Read, FileShare.None, FileOptions.Asynchronous);
        var network = new byte[64 * 1024];
        var saved = new byte[network.Length];
        var localLimit = new TokenBucket { Rate = state.BytesPerSecond };

        async Task ReadExtentAsync(Stream stream, long start, long end, bool compare)
        {
            for (var offset = start; offset < end;)
            {
                var count = await source.ReadBodyAsync(stream, network.AsMemory(0, (int)Math.Min(end - offset, network.Length)),
                    token).ConfigureAwait(false);
                if (count == 0) throw new IOException("The replacement response ended before the expected byte count.");
                await localLimit.WaitAsync(count, token).ConfigureAwait(false);
                await globalBucket.WaitAsync(count, token).ConfigureAwait(false);
                if (compare)
                {
                    await ReadSavedBytesAsync(file, saved.AsMemory(0, count), offset, token).ConfigureAwait(false);
                    if (!network.AsSpan(0, count).SequenceEqual(saved.AsSpan(0, count)))
                        throw new IOException("The replacement bytes do not match the saved partial file.");
                }
                else
                    await RandomAccess.WriteAsync(file, network.AsMemory(0, count), offset, token).ConfigureAwait(false);
                offset += count;
            }
        }

        async Task RequireEndAsync(Stream stream)
        {
            if (await source.ReadBodyAsync(stream, network.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
                throw new IOException("The replacement returned more bytes than expected.");
        }

        if (fillGaps)
        {
            using var response = await source.OpenAsync(state, state.Segments[0], headers, token).ConfigureAwait(false);
            if (RemoteFile.KeyFor(response.RequestMessage?.RequestUri ?? state.Url) != state.ResourceKey ||
                (response.Content.Headers.ContentLength is { } length && length != state.Size))
                throw new IOException("The replacement changed while it was being verified.");
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            foreach (var savedExtent in state.Segments)
            {
                await ReadExtentAsync(stream, savedExtent.StartOffset, savedExtent.CurrentOffset, compare: true).ConfigureAwait(false);
                await ReadExtentAsync(stream, savedExtent.CurrentOffset, savedExtent.EndOffset!.Value + 1, compare: false)
                    .ConfigureAwait(false);
            }
            await RequireEndAsync(stream).ConfigureAwait(false);
            RandomAccess.FlushToDisk(file);
            return;
        }

        foreach (var extent in state.Segments.Where(segment => segment.BytesWritten > 0))
        {
            var verification = extent with { CurrentOffset = extent.StartOffset, EndOffset = extent.CurrentOffset - 1 };
            using var response = await source.OpenAsync(state, verification, headers, token).ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await ReadExtentAsync(stream, extent.StartOffset, extent.CurrentOffset, compare: true).ConfigureAwait(false);
            await RequireEndAsync(stream).ConfigureAwait(false);
        }
    }

    private static async Task ReadSavedBytesAsync(SafeFileHandle file, Memory<byte> buffer, long offset, CancellationToken token)
    {
        while (!buffer.IsEmpty)
        {
            var read = await RandomAccess.ReadAsync(file, buffer, offset, token).ConfigureAwait(false);
            if (read == 0) throw new IOException("The staged partial file ended unexpectedly.");
            offset += read;
            buffer = buffer[read..];
        }
    }
}
