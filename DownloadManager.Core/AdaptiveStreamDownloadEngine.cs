using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace DownloadManager.Core;

internal sealed class AdaptiveStreamDownloadEngine(HttpDownloadSource source, FfmpegMuxerService muxer,
    SafePathValidator? outputPaths = null)
{
    private sealed record WorkPart(int Index, MediaPart Part, string Path, Uri ManifestUrl);

    public static string Workspace(Guid id) =>
        new SafePathValidator().DirectoryPath(Path.Combine(Path.GetTempPath(), "WinUIDownloadManager", id.ToString("D")));

    public static void Cleanup(Guid id)
    {
        var path = Workspace(id);
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }

    public async Task<MediaChoice[]> InspectAsync(Uri url, DownloadHeaders? headers, CancellationToken token)
    {
        var (basis, text) = await ReadManifestAsync(url, url, headers, token).ConfigureAwait(false);
        return text.TrimStart('\uFEFF', '\r', '\n', ' ', '\t').StartsWith("#EXTM3U", StringComparison.Ordinal)
            ? HlsManifest.Parse(basis, text, async (playlist, cancellation) =>
            {
                var scoped = HttpDownloadSource.SameOrigin(url, basis) ? headers : HttpDownloadSource.PublicHeaders(headers);
                var (resolved, body) = await ReadManifestAsync(basis, playlist, scoped, cancellation).ConfigureAwait(false);
                return HlsManifest.ParseMedia(resolved, body);
            })
            : DashManifest.Parse(basis, text);
    }

    public async Task<DownloadState> RunAsync(DownloadState state, DownloadHeaders? headers, TokenBucket global,
        Func<DownloadState, bool, Task> checkpoint, Action<DownloadProgress> report, CancellationToken token)
    {
        var executable = muxer.FindExecutable();
        var choices = await InspectAsync(state.Url, headers, token).ConfigureAwait(false);
        var choice = state.QualityId is null ? choices.OrderByDescending(item => item.Quality.Height)
            .ThenByDescending(item => item.Quality.Bandwidth).First() :
            choices.FirstOrDefault(item => item.Quality.Id == state.QualityId)
                ?? throw new InvalidDataException("The selected stream quality is no longer available.");
        var plan = await choice.Resolve(token).ConfigureAwait(false);
        var identity = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(plan)));
        var workspace = Workspace(state.Id);

        // Commit the reset before any files can be replaced by a different manifest.
        if (state.Adaptive?.ManifestHash != identity)
        {
            state = state with { Adaptive = new AdaptiveCheckpoint(identity, 0, 0, []), Size = null, Segments = [] };
            await checkpoint(state, true).ConfigureAwait(false);
            Cleanup(state.Id);
        }
        Directory.CreateDirectory(workspace);
        var primary = PlanParts(plan.Primary, "primary", 0);
        var audio = plan.Audio is null ? [] : PlanParts(plan.Audio, "audio", primary.Length);
        var work = primary.Concat(audio).ToArray();
        var saved = state.Adaptive!.Completed;
        var completed = new ConcurrentDictionary<int, long>();
        foreach (var item in work)
        {
            if (saved.TryGetValue(item.Index, out var length) && File.Exists(item.Path) &&
                new FileInfo(item.Path).Length == length)
                completed[item.Index] = length;
        }

        DownloadState Snapshot(DownloadStatus status)
        {
            var items = completed.ToDictionary();
            return state with
            {
                Status = status,
                Adaptive = new AdaptiveCheckpoint(identity, work.Length, items.Values.Sum(), items)
            };
        }

        var initial = Snapshot(DownloadStatus.Downloading);
        await checkpoint(initial, true).ConfigureAwait(false);
        using var workers = new SemaphoreSlim(state.SegmentCount);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var local = new TokenBucket { Rate = state.BytesPerSecond };
        var keys = new ConcurrentDictionary<MediaKey, Lazy<Task<byte[]>>>();
        long transferred = 0;
        var nextPart = -1;
        var pending = work.Where(part => !completed.ContainsKey(part.Index)).ToArray();
        var transfer = Task.WhenAll(Enumerable.Range(0, Math.Min(state.SegmentCount, pending.Length)).Select(_ => WorkerAsync()));
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(450));
        var lastSample = Stopwatch.GetTimestamp();
        var lastSave = lastSample;
        var lastBytes = 0L;
        double speed = 0;
        try
        {
            while (!transfer.IsCompleted)
            {
                if (await Task.WhenAny(transfer, timer.WaitForNextTickAsync().AsTask()).ConfigureAwait(false) == transfer)
                    break;
                var snapshot = Snapshot(DownloadStatus.Downloading);
                var now = Stopwatch.GetTimestamp();
                var bytes = Interlocked.Read(ref transferred);
                var elapsed = Stopwatch.GetElapsedTime(lastSample, now).TotalSeconds;
                speed += ((bytes - lastBytes) / elapsed - speed) * (1 - Math.Exp(-elapsed / 2));
                lastSample = now;
                lastBytes = bytes;
                if (Stopwatch.GetElapsedTime(lastSave, now) >= TimeSpan.FromSeconds(2))
                {
                    await checkpoint(snapshot, false).ConfigureAwait(false);
                    lastSave = now;
                }
                report(new DownloadProgress(snapshot, speed));
            }
            await transfer.ConfigureAwait(false);
        }
        catch
        {
            stop.Cancel();
            try { await transfer.ConfigureAwait(false); }
            catch (Exception) { /* Checkpoint completed files after all workers stop. */ }
            await checkpoint(Snapshot(DownloadStatus.Downloading), true).ConfigureAwait(false);
            throw;
        }
        finally
        {
            foreach (var key in keys.Values)
                if (key.IsValueCreated && key.Value.IsCompletedSuccessfully)
                    CryptographicOperations.ZeroMemory(key.Value.Result);
        }

        var merging = Snapshot(DownloadStatus.Merging);
        await checkpoint(merging, true).ConfigureAwait(false);
        report(new DownloadProgress(merging, PhasePercent: 0));
        var input = await AssembleAsync(primary, "primary", token).ConfigureAwait(false);
        var secondary = audio.Length > 0 ? await AssembleAsync(audio, "audio", token).ConfigureAwait(false) : null;
        (outputPaths ?? new SafePathValidator()).ValidateStored(state);
        try
        {
            await muxer.RemuxAsync(executable, input, secondary, state.PartialPath, plan.Primary.Duration,
                percent => report(new DownloadProgress(merging, PhasePercent: percent)), token).ConfigureAwait(false);
        }
        catch
        {
            File.Delete(state.PartialPath);
            throw;
        }
        return merging with { Size = new FileInfo(state.PartialPath).Length };

        WorkPart[] PlanParts(MediaTrack track, string role, int offset)
        {
            var folder = Path.Combine(workspace, role);
            Directory.CreateDirectory(folder);
            folder = new SafePathValidator().DirectoryPath(folder);
            return track.Parts.Select((part, index) => new WorkPart(offset + index, part,
                SafePathValidator.DestinationInDirectory(folder, $"seg_{index + 1:D5}.{part.Extension}"),
                track.ManifestUrl ?? state.Url)).ToArray();
        }

        async Task WorkerAsync()
        {
            await workers.WaitAsync(stop.Token).ConfigureAwait(false);
            try
            {
                for (var i = Interlocked.Increment(ref nextPart); i < pending.Length;
                    i = Interlocked.Increment(ref nextPart))
                {
                    stop.Token.ThrowIfCancellationRequested();
                    var item = pending[i];
                    var scopedHeaders = HttpDownloadSource.SameOrigin(state.Url, item.ManifestUrl)
                        ? headers : HttpDownloadSource.PublicHeaders(headers);
                    var key = item.Part.Key is { } descriptor
                        ? await keys.GetOrAdd(descriptor, value => new Lazy<Task<byte[]>>(
                            () => ReadKeyWithRetryAsync(item.ManifestUrl, value.Url, scopedHeaders, stop.Token))).Value.ConfigureAwait(false)
                        : null;
                    await HttpDownloadSource.RetrySegmentAsync(async () =>
                    {
                        completed[item.Index] = await DownloadPartAsync(item.ManifestUrl, item, scopedHeaders, key, global, local,
                            count => Interlocked.Add(ref transferred, count), stop.Token).ConfigureAwait(false);
                    }, stop.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                stop.Cancel();
                throw;
            }
            finally { workers.Release(); }
        }

        async Task<string> AssembleAsync(WorkPart[] parts, string name, CancellationToken cancellation)
        {
            var extension = parts[0].Part.Extension;
            var path = new SafePathValidator().Destination(workspace, name + "." + (extension == "m4s" ? "mp4" : extension));
            SafePathValidator.ValidateFile(path);
            await using var output = File.Create(path);
            foreach (var part in parts)
            {
                cancellation.ThrowIfCancellationRequested();
                SafePathValidator.ValidateFile(part.Path);
                await using var input = File.OpenRead(part.Path);
                await input.CopyToAsync(output, cancellation).ConfigureAwait(false);
            }
            return path;
        }
    }

    private async Task<(Uri Url, string Text)> ReadManifestAsync(Uri origin, Uri url, DownloadHeaders? headers,
        CancellationToken token)
    {
        using var response = await GetAsync(origin, url, null, headers, token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var buffer = new char[8192];
        var body = new System.Text.StringBuilder();
        int count;
        while ((count = await source.ReadBodyAsync(cancellation => reader.ReadAsync(buffer.AsMemory(), cancellation),
            token).ConfigureAwait(false)) != 0)
        {
            if (body.Length + count > 8 * 1024 * 1024)
                throw new InvalidDataException("The stream manifest exceeds the size limit.");
            body.Append(buffer, 0, count);
        }
        return (response.RequestMessage?.RequestUri ?? url, body.ToString());
    }

    private async Task<byte[]> ReadKeyAsync(Uri origin, Uri url, DownloadHeaders? headers, CancellationToken token)
    {
        using var response = await GetAsync(origin, url, null, headers, token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var data = new byte[17];
        try
        {
            var count = 0;
            while (count < data.Length)
            {
                var read = await source.ReadBodyAsync(stream, data.AsMemory(count), token).ConfigureAwait(false);
                if (read == 0) break;
                count += read;
            }
            if (count != 16) throw new InvalidDataException("An HLS AES-128 key must contain exactly 16 bytes.");
            return data[..16];
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private async Task<byte[]> ReadKeyWithRetryAsync(Uri origin, Uri url, DownloadHeaders? headers, CancellationToken token)
    {
        byte[] result = [];
        await HttpDownloadSource.RetrySegmentAsync(async () =>
            result = await ReadKeyAsync(origin, url, headers, token).ConfigureAwait(false), token).ConfigureAwait(false);
        return result;
    }

    private async Task<long> DownloadPartAsync(Uri origin, WorkPart item, DownloadHeaders? headers, byte[]? key,
        TokenBucket global, TokenBucket local, Action<int> progress, CancellationToken token)
    {
        var partial = item.Path + ".part";
        new SafePathValidator().DirectoryPath(Path.GetDirectoryName(item.Path)!);
        SafePathValidator.ValidateFile(item.Path);
        SafePathValidator.ValidateFile(partial);
        using var response = await GetAsync(origin, item.Part.Url, item.Part.Range, headers, token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var aes = key is null ? null : Aes.Create();
        using var transform = aes?.CreateDecryptor(key!, item.Part.Iv!);
        await using var decrypted = transform is null ? null : new CryptoStream(stream, transform, CryptoStreamMode.Read,
            leaveOpen: true);
        Stream input = decrypted ?? (Stream)stream;
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        long length = 0;
        try
        {
            await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous))
            {
                while (true)
                {
                    var rate = global.Rate;
                    var localRate = local.Rate;
                    if (localRate > 0)
                        rate = rate == 0 ? localRate : Math.Min(rate, localRate);
                    var requested = rate > 0 ? (int)Math.Min(buffer.Length, Math.Max(1, rate / 8)) : buffer.Length;
                    var count = await source.ReadBodyAsync(input, buffer.AsMemory(0, requested), token).ConfigureAwait(false);
                    if (count == 0)
                        break;
                    await local.WaitAsync(count, token).ConfigureAwait(false);
                    await global.WaitAsync(count, token).ConfigureAwait(false);
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    progress(count);
                    length += count;
                }
                if (length == 0 || (key is null &&
                    (item.Part.Range is { } range ? range.End - range.Start + 1 : response.Content.Headers.ContentLength)
                    is { } expected && length != expected))
                    throw new TransientBodyException("An adaptive media segment was incomplete.");
                output.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(partial, item.Path, overwrite: true);
            return length;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: key is not null);
            File.Delete(partial);
        }
    }

    internal async Task<HttpResponseMessage> GetAsync(Uri origin, Uri url, MediaRange? range, DownloadHeaders? headers,
        CancellationToken token)
    {
        var requestHeaders = HttpDownloadSource.SameOrigin(origin, url) ? headers : HttpDownloadSource.PublicHeaders(headers);
        var response = await source.SendAsync(url, HttpMethod.Get,
            range is null ? null : new RangeHeaderValue(range.Start, range.End), null, requestHeaders, token,
            allowSameOriginRedirectHeaders: true).ConfigureAwait(false);
        var contentRange = response.Content.Headers.ContentRange;
        if ((range is null && response.StatusCode == HttpStatusCode.OK ||
            range is not null && response.StatusCode == HttpStatusCode.PartialContent && contentRange?.Unit == "bytes" &&
            contentRange.From == range.Start && contentRange.To == range.End) &&
            response.Content.Headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            return response;

        using (response)
        {
            response.EnsureSuccessStatusCode();
            throw new IOException("The media server returned an unexpected segment response.");
        }
    }
}

