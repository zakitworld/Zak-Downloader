namespace DownloadManager.Core;

public enum DownloadStatus { Queued, Downloading, Paused, Completed, Failed, Finalizing, Merging, VerificationFailed, LinkExpired, Superseded }
public enum DuplicatePolicy { Ask, Rename, Overwrite }
public sealed record OverwriteTarget(Guid DownloadId, long Length, DateTime CreationUtc, DateTime LastWriteUtc);

public sealed record DownloadRequest(Uri Url, string Directory, string? FileName = null,
    int SegmentCount = 8, long BytesPerSecond = 0, DownloadHeaders? Headers = null,
    string? QualityId = null, QueueAssignment? Queue = null, MediaSelection? Media = null,
    DuplicatePolicy DuplicatePolicy = DuplicatePolicy.Ask, Guid? ExpectedDuplicateId = null);

public record DownloadHeaders(string? Cookies = null, string? Referer = null,
    string? UserAgent = null, string? Authorization = null, string? Origin = null);

public sealed record DownloadRequestHeaders(string? Cookie = null, string? Referer = null,
    string? UserAgent = null, string? Authorization = null) : DownloadHeaders(Cookie, Referer, UserAgent, Authorization);

public sealed record SegmentProgress(long StartOffset, long CurrentOffset, long? EndOffset)
{
    public long BytesWritten => CurrentOffset - StartOffset;
}

public sealed record AdaptiveCheckpoint(string ManifestHash, int TotalSegments, long Bytes,
    Dictionary<int, long> Completed);

public sealed record FinalizationIntent(string StagedPath, long ExpectedLength, string Sha256);

public sealed record DownloadState(Guid Id, Uri Url, string Path, int SegmentCount, long BytesPerSecond,
    long? Size, bool SupportsRanges, string? ETag, DateTimeOffset? LastModified,
    DownloadStatus Status, DateTimeOffset? LastTry, SegmentProgress[] Segments, string? Error = null,
    bool IsAdaptive = false, string? QualityId = null, AdaptiveCheckpoint? Adaptive = null, string? ResourceKey = null,
    FinalizationIntent? Finalization = null, QueueAssignment? Queue = null, DateTimeOffset? CompletedUtc = null,
    DateTimeOffset? QueuedUtc = null, bool VerifiedReplacementComplete = false, string? OriginalFileName = null,
    MediaSelection? Media = null, OverwriteTarget? Overwrite = null, long? ExpectedSize = null,
    string? TechnicalDetails = null)
{
    internal string PartialPath => Path + "." + Id.ToString("N") + ".part";
    public long BytesWritten => Adaptive?.Bytes ?? Segments.Sum(segment => segment.BytesWritten);
    public double? Percent => Status == DownloadStatus.Completed ? 100 :
        Adaptive is { TotalSegments: > 0 } media ? 100d * media.Completed.Count / media.TotalSegments :
        Size is > 0 ? Math.Clamp(100d * BytesWritten / Size.Value, 0, 100) : null;
}

public sealed record DownloadProgress(DownloadState State, double TransferRate = 0, TimeSpan? Eta = null, double? PhasePercent = null);

