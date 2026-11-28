using System.Globalization;
using System.Text.RegularExpressions;

namespace DownloadManager.Core;

public sealed record StreamQuality(string Id, int Height, long Bandwidth, string? Codecs)
{
    public int Width { get; init; }
    public string Label => $"{(Height > 0 ? $"{Height}p" : "Default quality")}" +
        (Bandwidth >= 1_000_000 ? $" ({Bandwidth / 1_000_000d:0.##} Mbps)" :
            Bandwidth > 0 ? $" ({Bandwidth / 1000d:0.#} Kbps)" : "");
}

internal sealed record MediaRange(long Start, long End);
internal sealed record MediaKey(Uri Url, Uri Playlist, int Generation);
internal sealed record MediaPart(Uri Url, string Extension, MediaRange? Range = null, MediaKey? Key = null,
    byte[]? Iv = null);
internal sealed record MediaTrack(MediaPart[] Parts, double Duration, Uri? ManifestUrl = null);
internal sealed record MediaPlan(MediaTrack Primary, MediaTrack? Audio = null);
internal sealed record MediaChoice(StreamQuality Quality, Func<CancellationToken, Task<MediaPlan>> Resolve);

internal static class AdaptiveManifest
{
    public const int PartLimit = 50_000;

    public static bool Matches(Uri? url, string? mime = null) =>
        url?.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) == true ||
        url?.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase) == true ||
        mime?.ToLowerInvariant() is "application/vnd.apple.mpegurl" or "application/x-mpegurl" or "application/dash+xml";

    public static Uri Resolve(Uri basis, string relative)
    {
        if (!Uri.TryCreate(basis, relative, out var url) || url.Scheme is not ("http" or "https") ||
            url.UserInfo.Length != 0)
            throw new InvalidDataException("A manifest contains an invalid media URL.");
        return url;
    }

    public static long Number(string? text, long fallback = 0) => text is null ? fallback :
        long.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);

    public static string Extension(Uri url, string fallback) => Path.GetExtension(url.AbsolutePath).ToLowerInvariant() switch
    {
        ".ts" => "ts", ".m4s" => "m4s", ".mp4" => "mp4", ".aac" => "aac", _ => fallback
    };

    public static Regex TemplateToken { get; } = new(@"\$\$|\$(RepresentationID|Number|Time|Bandwidth)(?:%0([1-9][0-9]?)d)?\$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
}

