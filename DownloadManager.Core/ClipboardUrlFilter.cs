namespace DownloadManager.Core;

public sealed class ClipboardUrlFilter(TimeProvider? timeProvider = null)
{
    private static readonly HashSet<string> extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".xz", ".bz2", ".iso", ".exe", ".msi", ".msix", ".msixbundle",
        ".appx", ".appxbundle", ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".pptx", ".epub", ".mp4", ".mkv",
        ".webm", ".mov", ".avi", ".mp3", ".m4a", ".wav", ".flac", ".ogg", ".m3u8", ".mpd", ".bin"
    };
    private readonly Dictionary<string, DateTimeOffset> recent = new(StringComparer.Ordinal);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public Uri? Accept(string? text)
    {
        var candidate = text?.Trim();
        if (candidate is null || candidate.Length > 16 * 1024 || candidate.Any(char.IsWhiteSpace) ||
            !Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Host.Length == 0 ||
            !extensions.Contains(Path.GetExtension(Uri.UnescapeDataString(uri.AbsolutePath))))
            return null;

        var now = clock.GetUtcNow();
        foreach (var stale in recent.Where(item => item.Value <= now).Select(item => item.Key).ToArray())
            recent.Remove(stale);
        var key = uri.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped);
        if (recent.ContainsKey(key)) return null;
        if (recent.Count >= 64) recent.Remove(recent.MinBy(item => item.Value).Key);
        recent[key] = now.AddMinutes(5);
        return uri;
    }
}
