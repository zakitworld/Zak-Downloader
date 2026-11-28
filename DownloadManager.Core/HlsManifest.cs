using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using static DownloadManager.Core.AdaptiveManifest;

namespace DownloadManager.Core;

internal static class HlsManifest
{
    private static readonly Regex Attribute = new("(?:^|,)([A-Z0-9-]+)=(\"[^\"]*\"|[^,]*)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static MediaChoice[] Parse(Uri url, string text, Func<Uri, CancellationToken, Task<MediaTrack>> load)
    {
        var lines = Lines(text);
        var renditions = lines.Where(line => line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
            .Select(Attributes).Where(fields => fields.GetValueOrDefault("TYPE") == "AUDIO").ToArray();

        var choices = new List<MediaChoice>();
        var qualityIds = new Dictionary<string, int>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
                continue;
            var fields = Attributes(lines[i]);
            if (++i >= lines.Length || lines[i].StartsWith('#'))
                throw new InvalidDataException("A video variant has no playlist URL.");
            var video = Resolve(url, lines[i]);
            var resolution = fields.GetValueOrDefault("RESOLUTION", "").Split('x');
            var bandwidth = Number(fields.GetValueOrDefault("AVERAGE-BANDWIDTH") ?? fields.GetValueOrDefault("BANDWIDTH"));
            var codecs = fields.GetValueOrDefault("CODECS");
            var group = fields.GetValueOrDefault("AUDIO");
            var profile = $"hls:{string.Join("x", resolution)}:{bandwidth}:{codecs}:{group}";
            qualityIds[profile] = qualityIds.GetValueOrDefault(profile) + 1;
            var quality = new StreamQuality($"{profile}:{qualityIds[profile]}",
                resolution.Length == 2 ? checked((int)Number(resolution[1])) : 0,
                bandwidth, codecs)
            {
                Width = resolution.Length == 2 ? checked((int)Number(resolution[0])) : 0
            };
            var audioFields = group is null ? null : renditions.Where(item => item.GetValueOrDefault("GROUP-ID") == group)
                .OrderByDescending(item => item.GetValueOrDefault("DEFAULT") == "YES")
                .ThenByDescending(item => item.GetValueOrDefault("AUTOSELECT") == "YES").FirstOrDefault();
            var audio = audioFields?.GetValueOrDefault("URI") is { } audioUrl ? Resolve(url, audioUrl) : null;
            choices.Add(new MediaChoice(quality, async token =>
            {
                var primary = load(video, token);
                if (audio is null || audio == video)
                    return new MediaPlan(await primary.ConfigureAwait(false));
                var secondary = load(audio, token);
                await Task.WhenAll(primary, secondary).ConfigureAwait(false);
                return new MediaPlan(await primary.ConfigureAwait(false), await secondary.ConfigureAwait(false));
            }));
        }
        return choices.Count > 0 ? choices.ToArray() :
            [new MediaChoice(new("hls:media", 0, 0, null),
                _ => Task.FromResult(new MediaPlan(ParseMedia(url, text))))];
    }

    public static MediaTrack ParseMedia(Uri basis, string text)
    {
        var lines = Lines(text);
        if (!lines.Contains("#EXT-X-ENDLIST"))
            throw new NotSupportedException("This HLS playlist is still live. Choose a completed recording.");

        var parts = new List<MediaPart>();
        var sequence = 0L;
        var keyGeneration = 0;
        var duration = 0d;
        var nextDuration = (double?)null;
        MediaKey? key = null;
        byte[]? explicitIv = null;
        MediaPart? map = null;
        MediaPart? previousMedia = null;
        string? pendingRange = null;
        foreach (var line in lines)
        {
            var separator = line.IndexOf(':');
            var tag = separator < 0 ? line : line[..separator];
            var value = separator < 0 ? "" : line[(separator + 1)..];
            switch (tag)
            {
                case "#EXT-X-MEDIA-SEQUENCE":
                    sequence = Number(value);
                    if (sequence < 0) throw new InvalidDataException("Invalid HLS media sequence.");
                    break;
                case "#EXTINF":
                    nextDuration = double.Parse(value.Split(',')[0], CultureInfo.InvariantCulture);
                    if (!double.IsFinite(nextDuration.Value) || nextDuration.Value < 0)
                        throw new InvalidDataException("Invalid HLS segment duration.");
                    break;
                case "#EXT-X-BYTERANGE":
                    pendingRange = value;
                    break;
                case "#EXT-X-KEY":
                    var fields = Attributes(line);
                    var method = fields.GetValueOrDefault("METHOD");
                    if (method == "NONE")
                    {
                        key = null;
                        explicitIv = null;
                        break;
                    }
                    if (method != "AES-128" || fields.GetValueOrDefault("KEYFORMAT", "identity") != "identity")
                        throw new NotSupportedException("This HLS encryption format is unsupported. Only AES-128 identity keys are supported.");
                    key = new MediaKey(Resolve(basis, Required(fields, "URI")), basis, ++keyGeneration);
                    explicitIv = fields.GetValueOrDefault("IV") is { } hex ? ReadIv(hex) : null;
                    break;
                case "#EXT-X-MAP":
                    var init = Attributes(line);
                    var initUrl = Resolve(basis, Required(init, "URI"));
                    if (key is not null && explicitIv is null)
                        throw new InvalidDataException("An encrypted HLS initialization segment requires an IV.");
                    var candidate = new MediaPart(initUrl, "mp4",
                        ReadRange(init.GetValueOrDefault("BYTERANGE"), initUrl, map), key, explicitIv);
                    if (map is not null && (map.Url != candidate.Url || map.Range != candidate.Range ||
                        map.Key != candidate.Key || !(map.Iv ?? []).SequenceEqual(candidate.Iv ?? [])))
                        throw new NotSupportedException("This HLS playlist changes initialization segments.");
                    if (map is null)
                        parts.Add(candidate);
                    map = candidate;
                    break;
                case "#EXT-X-DISCONTINUITY":
                case "#EXT-X-GAP":
                    throw new NotSupportedException("This HLS playlist contains gaps or discontinuities.");
                default:
                    if (line.StartsWith('#'))
                        break;
                    if (nextDuration is null)
                        throw new InvalidDataException("An HLS media segment has no duration.");
                    var uri = Resolve(basis, line);
                    var range = ReadRange(pendingRange, uri, previousMedia);
                    var iv = key is null ? null : explicitIv ?? SequenceIv(sequence);
                    previousMedia = new MediaPart(uri, Extension(uri, map is null ? "ts" : "m4s"), range, key, iv);
                    parts.Add(previousMedia);
                    duration += nextDuration.Value;
                    sequence = checked(sequence + 1);
                    pendingRange = null;
                    nextDuration = null;
                    if (parts.Count > PartLimit)
                        throw new InvalidDataException("The playlist contains too many segments.");
                    break;
            }
        }

        if (previousMedia is null || nextDuration is not null)
            throw new InvalidDataException("The HLS playlist has missing media segments.");
        return new MediaTrack(parts.ToArray(), duration, basis);
    }

    private static string[] Lines(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || lines[0].TrimStart('\uFEFF') != "#EXTM3U")
            throw new InvalidDataException("Invalid HLS playlist.");
        return lines;
    }

    private static Dictionary<string, string> Attributes(string line) =>
        Attribute.Matches(line[(line.IndexOf(':') + 1)..]).ToDictionary(match => match.Groups[1].Value,
            match => match.Groups[2].Value.Trim('"'));

    private static string Required(Dictionary<string, string> values, string key) =>
        values.GetValueOrDefault(key) ?? throw new InvalidDataException($"HLS is missing its {key} attribute.");

    private static MediaRange? ReadRange(string? text, Uri url, MediaPart? previous)
    {
        if (text is null) return null;
        var values = text.Split('@');
        var length = Number(values[0]);
        var start = values.Length == 2 ? Number(values[1]) : previous?.Url == url && previous.Range is { } range
            ? checked(range.End + 1) : throw new InvalidDataException("HLS byte range has no starting offset.");
        if (length <= 0 || start < 0) throw new InvalidDataException("Invalid HLS byte range.");
        return new MediaRange(start, checked(start + length - 1));
    }

    private static byte[] SequenceIv(long sequence)
    {
        var iv = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(iv.AsSpan(8), sequence);
        return iv;
    }

    private static byte[] ReadIv(string hex)
    {
        if (!hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || hex.Length is < 3 or > 34)
            throw new InvalidDataException("Invalid HLS AES-128 IV.");
        return Convert.FromHexString(hex[2..].PadLeft(32, '0'));
    }
}

