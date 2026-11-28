using CommunityToolkit.Mvvm.ComponentModel;
using DownloadManager.Core;

namespace DownloadManager.App;

public sealed class DownloadRow(DownloadProgress progress) : ObservableObject
{
    private DownloadProgress current = progress;
    internal DownloadState State => current.State;
    public Guid Id => current.State.Id;
    public string FileName => Path.GetFileName(current.State.Path);
    public string FilePath => current.State.Path;
    public string Url => current.State.Url.AbsoluteUri;
    public DownloadStatus Status => current.State.Status;
    public bool IsActive => Status is DownloadStatus.Downloading or DownloadStatus.Merging;
    private double? DisplayPercent => Status == DownloadStatus.Merging || current.State.Media is not null &&
        Status == DownloadStatus.Downloading ? current.PhasePercent : current.State.Percent;
    public string StatusText => Status switch
    {
        DownloadStatus.Finalizing => "Finishing",
        DownloadStatus.LinkExpired => "Link expired",
        DownloadStatus.Superseded => "Replaced",
        _ => Status.ToString()
    };
    public string Error => current.State.Error ?? "";
    public string TechnicalDetails => current.State.TechnicalDetails ?? "";
    public Microsoft.UI.Xaml.Visibility TechnicalDetailsVisibility => string.IsNullOrEmpty(TechnicalDetails)
        ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
    public double Percent => DisplayPercent ?? 0;
    public bool IsIndeterminate => IsActive && DisplayPercent is null;
    public string ProgressText => Status == DownloadStatus.Downloading && current.State.Adaptive is { } media
        ? $"{media.Completed.Count}/{media.TotalSegments} segments"
        : DisplayPercent is { } percent ? $"{percent:0.#}%" : SizeText(current.State.BytesWritten);
    public string Size => current.State.Size is { } size ? SizeText(size) : "—";
    public string TransferRate => current.TransferRate > 0 ? SizeText(current.TransferRate) + "/s" : "—";
    public string TimeLeft => current.Eta is { } eta ? (eta.TotalDays >= 1 ? eta.ToString(@"d\.hh\:mm\:ss") : eta.ToString(@"hh\:mm\:ss")) : "—";
    public string LastTry => current.State.LastTry?.LocalDateTime.ToString("g") ?? "—";
    public SegmentRow[] Segments => current.State.Segments.Select((segment, index) =>
    {
        var length = segment.EndOffset - segment.StartOffset + 1;
        var percent = length is > 0 ? Math.Clamp(100d * segment.BytesWritten / length.Value, 0, 100)
            : Status == DownloadStatus.Completed ? 100 : 0;
        return new SegmentRow($"Segment {index + 1}", percent, SizeText(segment.BytesWritten),
            length is null && Status == DownloadStatus.Downloading);
    }).ToArray();

    public string Category => Path.GetExtension(FileName).ToLowerInvariant() switch
    {
        ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".xz" or ".bz2" => "Compressed",
        ".pdf" or ".doc" or ".docx" or ".txt" or ".xlsx" or ".csv" or ".pptx" or ".epub" => "Documents",
        ".mp3" or ".wav" or ".flac" or ".aac" or ".m4a" or ".ogg" => "Music",
        ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" or ".wmv" => "Video",
        ".exe" or ".msi" or ".msix" or ".msixbundle" or ".appx" => "Programs",
        _ => "Other"
    };

    public string Glyph => Category switch
    {
        "Compressed" => "\uF012",
        "Music" => "\uE8D6",
        "Video" => "\uE714",
        "Programs" => "\uE71D",
        _ => "\uE8A5"
    };

    public void Update(DownloadProgress value)
    {
        current = value;
        OnPropertyChanged(string.Empty);
    }

    private static string SizeText(double bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var unit = 0;
        while (bytes >= 1024 && unit < units.Length - 1)
        {
            bytes /= 1024;
            unit++;
        }
        return $"{bytes:0.##} {units[unit]}";
    }
}

public sealed record SegmentRow(string Name, double Percent, string Bytes, bool IsIndeterminate);

