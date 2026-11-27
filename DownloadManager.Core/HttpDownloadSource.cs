using System.Net;
using System.Net.Http.Headers;

namespace DownloadManager.Core;

internal sealed class RangeRejectedException() : IOException("The server rejected the byte range or the remote file changed.");

internal sealed record RemoteFile(long? Length, bool Ranges, string? ETag, DateTimeOffset? LastModified, string? Name, bool Adaptive = false)
{
    public RangeConditionHeaderValue? Validator =>
        EntityTagHeaderValue.TryParse(ETag, out var tag) && !tag.IsWeak
            ? new RangeConditionHeaderValue(tag)
            : LastModified is { } date ? new RangeConditionHeaderValue(date) : null;
}

internal sealed class HttpDownloadSource(HttpClient client)
{
    public async Task<RemoteFile> ProbeAsync(Uri url, DownloadHeaders? headers, CancellationToken token)
    {
        RemoteFile? head = null;
        try
        {
            using var response = await SendAsync(url, HttpMethod.Head, null, null, headers, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                head = Describe(response, response.Content.Headers.ContentLength,
                    response.Headers.AcceptRanges.Contains("bytes", StringComparer.OrdinalIgnoreCase));
                if (head.Adaptive || head.Length == 0 || head is { Length: > 0, Ranges: true })
                    return head;
            }
        }
        catch (HttpRequestException)
        {
            token.ThrowIfCancellationRequested();
        }

        using var probe = await SendAsync(url, HttpMethod.Get, new RangeHeaderValue(0, 0), null, headers, token)
            .ConfigureAwait(false);
        var range = probe.Content.Headers.ContentRange;
        if (probe.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && range?.Length == 0)
            return Describe(probe, 0, false);
        probe.EnsureSuccessStatusCode();
        var ranged = probe.StatusCode == HttpStatusCode.PartialContent &&
            range is { From: 0, To: 0, Length: > 0, Unit: "bytes" };
        var result = Describe(probe, ranged ? range!.Length :
            probe.StatusCode == HttpStatusCode.OK ? probe.Content.Headers.ContentLength : null, ranged);
        return result with { Name = result.Name ?? head?.Name };
    }

    public async Task<HttpResponseMessage> OpenAsync(DownloadState state, SegmentProgress segment,
        DownloadHeaders? headers, CancellationToken token)
    {
        var interval = state.SupportsRanges ? new RangeHeaderValue(segment.CurrentOffset, segment.EndOffset) : null;
        var validator = new RemoteFile(state.Size, state.SupportsRanges, state.ETag, state.LastModified, null).Validator;
        var response = await SendAsync(state.Url, HttpMethod.Get, interval, interval is null ? null : validator, headers, token)
            .ConfigureAwait(false);
        try
        {
            if (interval is not null)
            {
                if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent or
                    HttpStatusCode.RequestedRangeNotSatisfiable))
                    response.EnsureSuccessStatusCode();

                var range = response.Content.Headers.ContentRange;
                if (response.StatusCode != HttpStatusCode.PartialContent ||
                    range?.Unit != "bytes" || range.From != segment.CurrentOffset ||
                    range.To != segment.EndOffset || range.Length != state.Size ||
                    (validator?.EntityTag is { } expected && response.Headers.ETag is { } actual && !expected.Equals(actual)) ||
                    (validator?.Date is { } date && response.Content.Headers.LastModified is { } modified && date != modified))
                    throw new RangeRejectedException();
            }
            else
            {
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

    internal async Task<HttpResponseMessage> SendAsync(Uri uri, HttpMethod method, RangeHeaderValue? range,
        RangeConditionHeaderValue? validator, DownloadHeaders? headers, CancellationToken token,
        bool allowSameOriginRedirectHeaders = false)
    {
        for (var redirects = 0; redirects <= 10; redirects++)
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            request.Headers.Range = range;
            request.Headers.IfRange = validator;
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
                return response;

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

    private static RemoteFile Describe(HttpResponseMessage response, long? length, bool ranges)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        return new RemoteFile(length, ranges, response.Headers.ETag?.ToString(),
            response.Content.Headers.LastModified, disposition?.FileNameStar ?? disposition?.FileName?.Trim('"'),
            AdaptiveManifest.Matches(response.RequestMessage?.RequestUri,
                response.Content.Headers.ContentType?.MediaType));
    }
}

