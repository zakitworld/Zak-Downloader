using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace DownloadManager.Core;

internal sealed class RangeRejectedException() : IOException("The server rejected the byte range or the remote file changed.");
internal sealed class TransientBodyException(string message, Exception? cause = null) : IOException(message, cause);

internal sealed record RemoteFile(long? Length, bool Ranges, string? ETag, DateTimeOffset? LastModified,
    string? Name, Uri EffectiveUrl, bool Adaptive = false)
{
    public static EntityTagHeaderValue? StrongTag(string? value) =>
        EntityTagHeaderValue.TryParse(value, out var tag) && !tag.IsWeak && tag != EntityTagHeaderValue.Any
            ? tag : null;

    public RangeConditionHeaderValue? Validator => StrongTag(ETag) is { } tag ? new(tag) : null;

    public static string KeyFor(Uri url) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(url.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped))));

    public bool SizeMatchesRevision(DownloadState state) =>
        Length == state.Size && KeyFor(EffectiveUrl) == state.ResourceKey &&
        StrongTag(ETag) is { } tag && tag.Equals(StrongTag(state.ETag));
}

internal sealed class HttpDownloadSource(HttpClient client, TimeSpan bodyIdleTimeout)
{
    internal static bool IsExpiredResponse(Exception error) => error is HttpRequestException
    {
        StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone
    };

    internal async ValueTask<T> ReadBodyAsync<T>(Func<CancellationToken, ValueTask<T>> read, CancellationToken token)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(bodyIdleTimeout);
        try { return await read(idle.Token).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested && idle.IsCancellationRequested)
        {
            throw new TransientBodyException($"The server sent no data for {bodyIdleTimeout.TotalSeconds:g} seconds.", ex);
        }
        catch (IOException ex)
        {
            token.ThrowIfCancellationRequested();
            throw new TransientBodyException("The response body was interrupted.", ex);
        }
    }

    internal ValueTask<int> ReadBodyAsync(Stream stream, Memory<byte> buffer, CancellationToken token) =>
        ReadBodyAsync(cancellation => stream.ReadAsync(buffer, cancellation), token);

    internal static async Task RetrySegmentAsync(Func<Task> transfer, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await transfer().ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < 2 && !token.IsCancellationRequested && IsTransient(ex))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (1 << attempt)), token).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransient(Exception ex) => ex switch
    {
        TransientBodyException or OperationCanceledException => true,
        HttpRequestException { StatusCode: { } status } => (int)status is 408 or 429 or 500 or 502 or 503 or 504,
        HttpRequestException request => request.HttpRequestError is HttpRequestError.Unknown or
            HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded,
        _ => false
    };

    public async Task<RemoteFile> ProbeAsync(Uri url, DownloadHeaders? headers, CancellationToken token)
    {
        RemoteFile? head = null;
        try
        {
            using var response = await SendAsync(url, HttpMethod.Head, null, null, headers, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                head = Describe(url, response, response.Content.Headers.ContentLength, false);
                if (head.Adaptive || head.Length == 0)
                    return head;
            }
        }
        catch (HttpRequestException)
        {
            token.ThrowIfCancellationRequested();
        }

        using var probe = await SendAsync(url, HttpMethod.Get, new RangeHeaderValue(0, 0), null, headers, token)
            .ConfigureAwait(false);
        if (probe.StatusCode == HttpStatusCode.PreconditionRequired)
        {
            using var full = await OpenFullAsync(url, head?.Validator, head?.LastModified, headers, token).ConfigureAwait(false);
            full.EnsureSuccessStatusCode();
            if (full.StatusCode != HttpStatusCode.OK)
                throw new IOException("The server did not return complete file metadata.");
            var metadata = Describe(url, full, full.Content.Headers.ContentLength, false);
            return metadata with { Name = metadata.Name ?? head?.Name };
        }
        var range = probe.Content.Headers.ContentRange;
        if (probe.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && range?.Length == 0)
            return Describe(url, probe, 0, false);
        probe.EnsureSuccessStatusCode();
        var ranged = probe.StatusCode == HttpStatusCode.PartialContent &&
            range is { From: 0, To: 0, Length: > 0, Unit: "bytes" };
        var result = Describe(url, probe, ranged ? range!.Length :
            probe.StatusCode == HttpStatusCode.OK ? probe.Content.Headers.ContentLength : null, ranged);
        return result with { Name = result.Name ?? head?.Name };
    }

    public async Task<HttpResponseMessage> OpenAsync(DownloadState state, SegmentProgress segment,
        DownloadHeaders? headers, CancellationToken token)
    {
        var interval = state.SupportsRanges ? new RangeHeaderValue(segment.CurrentOffset, segment.EndOffset) : null;
        var validator = RemoteFile.StrongTag(state.ETag) is { } tag ? new RangeConditionHeaderValue(tag) : null;
        var response = interval is null
            ? await OpenFullAsync(state.Url, validator, state.LastModified, headers, token).ConfigureAwait(false)
            : await SendAsync(state.Url, HttpMethod.Get, interval, validator, headers, token,
                precondition: validator).ConfigureAwait(false);
        try
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone)
                response.EnsureSuccessStatusCode();
            if (validator is not null && state.ResourceKey != RemoteFile.KeyFor(response.RequestMessage?.RequestUri ?? state.Url))
                throw new RangeRejectedException();
            if (interval is not null)
            {
                if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent or
                    HttpStatusCode.RequestedRangeNotSatisfiable or HttpStatusCode.PreconditionRequired or
                    HttpStatusCode.PreconditionFailed))
                    response.EnsureSuccessStatusCode();

                var range = response.Content.Headers.ContentRange;
                if (response.StatusCode != HttpStatusCode.PartialContent ||
                    range?.Unit != "bytes" || range.From != segment.CurrentOffset ||
                    range.To != segment.EndOffset || range.Length != state.Size ||
                    validator?.EntityTag is not { } expected || !expected.Equals(response.Headers.ETag))
                    throw new RangeRejectedException();
            }
            else
            {
                if (response.StatusCode == HttpStatusCode.PreconditionFailed ||
                    (validator?.EntityTag is { } expected && response.Headers.ETag is { } actual && !expected.Equals(actual)))
                    throw new RangeRejectedException();
                response.EnsureSuccessStatusCode();
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new IOException("The server did not return a complete HTTP response.");
            }

            if (response.Content.Headers.ContentEncoding.Any(value =>
                !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("The server returned an unsupported content encoding.");

            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<HttpResponseMessage> OpenFullAsync(Uri url, RangeConditionHeaderValue? validator,
        DateTimeOffset? lastModified, DownloadHeaders? headers, CancellationToken token)
    {
        var response = await SendAsync(url, HttpMethod.Get, null, null, headers, token,
            precondition: validator).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PreconditionRequired)
            return response;

        response.Dispose();
        if (validator is null && lastModified is { } date)
        {
            response = await SendAsync(url, HttpMethod.Get, null, null, headers, token,
                precondition: new RangeConditionHeaderValue(date)).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.PreconditionRequired)
                return response;
            response.Dispose();
        }
        throw new HttpRequestException("The server refused a full-file download (HTTP 428 Precondition Required).",
            null, HttpStatusCode.PreconditionRequired);
    }

    internal async Task<HttpResponseMessage> SendAsync(Uri uri, HttpMethod method, RangeHeaderValue? range,
        RangeConditionHeaderValue? validator, DownloadHeaders? headers, CancellationToken token,
        bool allowSameOriginRedirectHeaders = false, RangeConditionHeaderValue? precondition = null)
    {
        for (var redirects = 0; redirects <= 10; redirects++)
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            request.Headers.Range = range;
            request.Headers.IfRange = validator;
            if (precondition?.EntityTag is { } tag)
                request.Headers.IfMatch.Add(tag);
            else
                request.Headers.IfUnmodifiedSince = precondition?.Date;
            if (headers is not null)
            {
                AddHeader(request, "Cookie", headers.Cookies);
                AddHeader(request, "User-Agent", headers.UserAgent);
                AddHeader(request, "Authorization", headers.Authorization);
                AddHeader(request, "Origin", headers.Origin);
                if (Uri.TryCreate(headers.Referer, UriKind.Absolute, out var referer) &&
                    referer.Scheme is "http" or "https" && string.IsNullOrEmpty(referer.UserInfo))
                    request.Headers.Referrer = referer;
            }

            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
                response.Headers.Location is not { } location)
            {
                response.RequestMessage ??= request;
                return response;
            }

            response.Dispose();
            if (!Uri.TryCreate(uri, location, out var target) || target.Scheme is not ("http" or "https") ||
                target.UserInfo.Length != 0)
                throw new HttpRequestException("The server returned an invalid redirect.");

            // Cookie scope was evaluated by the browser for the original URL path.
            if (!uri.Equals(target) && (!allowSameOriginRedirectHeaders || !SameOrigin(uri, target)))
                headers = PublicHeaders(headers);
            uri = target;
        }

        throw new HttpRequestException("The server exceeded the redirect limit.");
    }

    internal static bool SameOrigin(Uri left, Uri right) =>
        left.Scheme == right.Scheme && left.IdnHost == right.IdnHost && left.Port == right.Port;

    internal static DownloadHeaders? PublicHeaders(DownloadHeaders? headers) =>
        headers is null ? null : new DownloadHeaders(UserAgent: headers.UserAgent);

    private static void AddHeader(HttpRequestMessage request, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        if (value.Any(char.IsControl))
            throw new ArgumentException("A download header contains invalid characters.");
        request.Headers.TryAddWithoutValidation(name, value);
    }

    private static RemoteFile Describe(Uri originalUrl, HttpResponseMessage response, long? length, bool ranges)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        return new RemoteFile(length, ranges, response.Headers.ETag?.ToString(),
            response.Content.Headers.LastModified, disposition?.FileNameStar ?? disposition?.FileName?.Trim('"'),
            response.RequestMessage?.RequestUri ?? originalUrl,
            AdaptiveManifest.Matches(response.RequestMessage?.RequestUri,
                response.Content.Headers.ContentType?.MediaType));
    }
}

