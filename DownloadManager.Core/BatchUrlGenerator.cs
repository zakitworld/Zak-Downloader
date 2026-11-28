using System.Globalization;
using System.Text.RegularExpressions;

namespace DownloadManager.Core;

public static class BatchUrlGenerator
{
    public const int MaxItems = 1000;

    public static Uri ParseUrl(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var url) ||
            url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0 || url.Host.Length == 0)
            throw new ArgumentException("Enter an HTTP or HTTPS URL.");
        return url;
    }

    public static IReadOnlyList<Uri> ParseLines(string text)
    {
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length is 0 or > MaxItems) throw new ArgumentException("Enter between 1 and 1,000 URLs.");
        return lines.Select(ParseUrl).DistinctBy(Normalize).ToArray();
    }

    internal static string Normalize(Uri url) => url.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped);

    public static IReadOnlyList<Uri> Expand(string pattern)
    {
        pattern = pattern.Trim();
        var range = Regex.Match(pattern, @"\[(\d{1,9}|[A-Za-z])-(\d{1,9}|[A-Za-z])\]", RegexOptions.CultureInvariant);
        if (!range.Success || pattern[..range.Index].IndexOfAny(['[', ']']) >= 0 ||
            pattern[(range.Index + range.Length)..].IndexOfAny(['[', ']']) >= 0)
            throw new ArgumentException("Use one range such as [001-010] or [a-d].");
        var first = range.Groups[1].Value;
        var last = range.Groups[2].Value;
        int start, end;
        Func<int, string> render;
        if (int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out start) &&
            int.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out end))
        {
            var padded = first.Length > 1 && first[0] == '0' || last.Length > 1 && last[0] == '0';
            var width = padded ? Math.Max(first.Length, last.Length) : 1;
            render = value => value.ToString("D" + width, CultureInfo.InvariantCulture);
        }
        else if (first.Length == 1 && last.Length == 1 && char.IsAsciiLetter(first[0]) && char.IsAsciiLetter(last[0]) &&
            char.IsUpper(first[0]) == char.IsUpper(last[0]))
        {
            start = first[0];
            end = last[0];
            render = value => ((char)value).ToString();
        }
        else throw new ArgumentException("Range endpoints must both be numbers or letters in the same case.");

        if (end < start || end - start >= MaxItems)
            throw new ArgumentException("Ranges must be ascending and contain at most 1,000 URLs.");
        return Enumerable.Range(start, end - start + 1).Select(value =>
            ParseUrl(pattern[..range.Index] + render(value) + pattern[(range.Index + range.Length)..])).ToArray();
    }
}
