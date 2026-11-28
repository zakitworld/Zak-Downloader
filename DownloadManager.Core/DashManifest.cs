using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using static DownloadManager.Core.AdaptiveManifest;

namespace DownloadManager.Core;

internal static class DashManifest
{
    private sealed record Representation(XElement[] Scope, Uri BaseUrl, string Kind,
        string Id, long Bandwidth, int Width, int Height, string? Codecs, bool Protected);

    public static MediaChoice[] Parse(Uri url, string text)
    {
        using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 8 * 1024 * 1024
        });
        var root = XDocument.Load(reader).Root;
        if (root is null || root.Name.LocalName != "MPD")
            throw new InvalidDataException("Invalid DASH manifest.");
        if (Attr(root, "type") == "dynamic")
            throw new NotSupportedException("This DASH stream is live. Choose a completed recording.");
        var periods = Children(root, "Period").ToArray();
        if (periods.Length != 1)
            throw new NotSupportedException("DASH downloads require a single period.");

        var period = periods[0];
        var durationText = Attr(period, "duration") ?? Attr(root, "mediaPresentationDuration");
        var duration = durationText is null ? 0 : XmlConvert.ToTimeSpan(durationText).TotalSeconds;
        var representations = new List<Representation>();
        foreach (var adaptation in Children(period, "AdaptationSet"))
        foreach (var representation in Children(adaptation, "Representation"))
        {
            XElement[] scope = [root, period, adaptation, representation];
            var mime = Inherited(scope, "mimeType");
            var kind = Inherited(scope, "contentType") ?? mime?.Split('/')[0];
            if (kind is not ("video" or "audio")) continue;
            if (mime is not null && mime != kind + "/mp4") continue;
            var basis = scope.Aggregate(url, (current, item) => Child(item, "BaseURL") is { } part
                ? Resolve(current, part.Value.Trim()) : current);
            representations.Add(new Representation(scope, basis, kind,
                Attr(representation, "id") ?? "", Number(Inherited(scope, "bandwidth")),
                checked((int)Number(Inherited(scope, "width"))), checked((int)Number(Inherited(scope, "height"))),
                Inherited(scope, "codecs"), scope.Any(item => Child(item, "ContentProtection") is not null)));
        }

        var clear = representations.Where(track => !track.Protected).ToArray();
        var audio = clear.Where(track => track.Kind == "audio").MaxBy(track => track.Bandwidth);
        var primary = clear.Where(track => track.Kind == "video").ToArray();
        if (primary.Length == 0 && audio is not null && !representations.Any(track => track.Kind == "video"))
            primary = [audio];
        if (primary.Length == 0)
            throw new NotSupportedException("No supported clear DASH MP4 representation is available.");

        return primary.Select((track, index) => new MediaChoice(
            new StreamQuality("dash:" + (track.Id.Length == 0 ? index.ToString(CultureInfo.InvariantCulture) : track.Id), track.Height, track.Bandwidth, track.Codecs) { Width = track.Width },
            token =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(new MediaPlan(Build(track, url, duration, token),
                    track.Kind == "video" && audio is not null ? Build(audio, url, duration, token) : null));
            })).ToArray();
    }

    private static MediaTrack Build(Representation track, Uri manifestUrl, double duration, CancellationToken token)
    {
        var scopes = track.Scope.Reverse().ToArray();
        var kind = scopes.SelectMany(item => item.Elements())
            .FirstOrDefault(item => item.Name.LocalName is "SegmentTemplate" or "SegmentList" or "SegmentBase")?.Name.LocalName;
        if (kind is not ("SegmentTemplate" or "SegmentList"))
            throw new NotSupportedException("This DASH track requires SegmentTemplate or SegmentList.");
        var definitions = scopes.Select(item => Child(item, kind)).OfType<XElement>().ToArray();
        string? Property(string name) => definitions.Select(item => Attr(item, name)).FirstOrDefault(value => value is not null);
        XElement? Element(string name) => definitions.Select(item => Child(item, name)).FirstOrDefault(item => item is not null);

        var parts = new List<MediaPart>();
        var scale = Number(Property("timescale"), 1);
        var start = Number(Property("startNumber"), 1);
        var offset = Number(Property("presentationTimeOffset"));
        if (scale < 1 || start < 0 || offset < 0)
            throw new InvalidDataException("Invalid DASH segment timing.");
        if (duration <= 0 && Element("SegmentTimeline") is { } timing)
        {
            var entries = Children(timing, "S").ToArray();
            if (entries.All(item => Number(Attr(item, "r")) >= 0))
            {
                var end = entries.Aggregate(0L, (current, item) => checked(Number(Attr(item, "t"), current) +
                    Number(Attr(item, "d")) * (Number(Attr(item, "r")) + 1)));
                duration = Math.Max(0, (end - offset) / (double)scale);
            }
        }

        if (kind == "SegmentList")
        {
            if (Element("Initialization") is { } init)
                parts.Add(Part(track.BaseUrl, Attr(init, "sourceURL"), "mp4", Attr(init, "range")));
            var items = definitions.Select(item => Children(item, "SegmentURL").ToArray())
                .FirstOrDefault(values => values.Length > 0) ?? [];
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                parts.Add(Part(track.BaseUrl, Attr(item, "media"), "m4s", Attr(item, "mediaRange")));
                CheckCount(parts.Count);
            }
            if (items.Length == 0) throw new InvalidDataException("The DASH segment list is empty.");
            if (duration <= 0) duration = items.Length * (Number(Property("duration")) / (double)scale);
        }
        else
        {
            var media = Property("media") ?? throw new InvalidDataException("A DASH template has no media URL.");
            if (Property("initialization") is { } init)
                parts.Add(Part(track.BaseUrl, Expand(init, track, start, 0), "mp4", null));
            var initializationCount = parts.Count;
            var limit = duration > 0 ? checked(offset + (long)Math.Ceiling(duration * scale)) : (long?)null;
            void Add(long time)
            {
                token.ThrowIfCancellationRequested();
                CheckCount(parts.Count + 1);
                parts.Add(Part(track.BaseUrl, Expand(media, track, start, time), "m4s", null));
                start = checked(start + 1);
            }

            if (Element("SegmentTimeline") is { } timeline)
            {
                var items = Children(timeline, "S").ToArray();
                long time = 0;
                for (var i = 0; i < items.Length; i++)
                {
                    var item = items[i];
                    time = Number(Attr(item, "t"), time);
                    var length = Number(Attr(item, "d"));
                    var repeat = Number(Attr(item, "r"));
                    if (time < 0 || length <= 0 || repeat < -1)
                        throw new InvalidDataException("Invalid DASH timeline.");
                    var next = i + 1 < items.Length ? Attr(items[i + 1], "t") : null;
                    var end = next is not null ? Number(next) : limit;
                    if (repeat == -1 && (end is null || end <= time))
                        throw new InvalidDataException("A DASH timeline has an unbounded repeat.");
                    var count = repeat >= 0 ? checked(repeat + 1) : DivideUp(end!.Value - time, length);
                    for (long j = 0; j < count; j++)
                    {
                        Add(time);
                        time = checked(time + length);
                    }
                }
                if (duration <= 0) duration = Math.Max(0, (time - offset) / (double)scale);
            }
            else
            {
                var length = Number(Property("duration"));
                if (length <= 0 || limit is null)
                    throw new InvalidDataException("A DASH template requires a duration or segment timeline.");
                var last = Attr(definitions[0], "endNumber");
                var count = last is null ? DivideUp(limit.Value - offset, length) :
                    Math.Min(DivideUp(limit.Value - offset, length), checked(Number(last) - start + 1));
                for (long i = 0; i < count; i++) Add(checked(i * length));
            }

            if (parts.Count == initializationCount)
                throw new InvalidDataException("The DASH template produced no media segments.");
        }
        return new MediaTrack(parts.ToArray(), duration, manifestUrl);
    }

    private static long DivideUp(long value, long divisor) => value / divisor + (value % divisor == 0 ? 0 : 1);

    private static void CheckCount(int count)
    {
        if (count > PartLimit) throw new InvalidDataException("The DASH track contains too many segments.");
    }

    private static string Expand(string text, Representation track, long number, long time) =>
        TemplateToken.Replace(text, match =>
        {
            if (match.Value == "$$") return "$";
            if (match.Groups[1].Value == "RepresentationID") return track.Id;
            var value = match.Groups[1].Value switch
            {
                "Bandwidth" => track.Bandwidth,
                "Number" => number,
                _ => time
            };
            var digits = match.Groups[2].Success ? "D" + match.Groups[2].Value : "D";
            return value.ToString(digits, CultureInfo.InvariantCulture);
        });

    private static MediaPart Part(Uri basis, string? source, string fallback, string? bytes)
    {
        var url = source is null ? basis : Resolve(basis, source);
        MediaRange? range = null;
        if (bytes is not null)
        {
            var offsets = bytes.Split('-');
            if (offsets.Length != 2) throw new InvalidDataException("Invalid DASH byte range.");
            var start = Number(offsets[0]);
            var end = Number(offsets[1]);
            if (start < 0 || end < start) throw new InvalidDataException("Invalid DASH byte range.");
            range = new MediaRange(start, end);
        }
        return new MediaPart(url, Extension(url, fallback), range);
    }

    private static string? Inherited(IEnumerable<XElement> scope, string name) =>
        scope.Reverse().Select(item => Attr(item, name)).FirstOrDefault(value => value is not null);

    private static string? Attr(XElement item, string name) => (string?)item.Attribute(name);
    private static XElement? Child(XElement item, string name) => Children(item, name).FirstOrDefault();
    private static IEnumerable<XElement> Children(XElement item, string name) => item.Elements(item.Name.Namespace + name);
}

