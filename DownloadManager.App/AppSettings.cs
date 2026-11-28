using Microsoft.UI.Xaml;
using Windows.Storage;

namespace DownloadManager.App;

public sealed class AppSettings
{
    private readonly IDictionary<string, object> values = ApplicationData.Current.LocalSettings.Values;

    public string Directory
    {
        get => values.TryGetValue(nameof(Directory), out var value) && value is string path
            ? path : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        set => values[nameof(Directory)] = value;
    }

    public ElementTheme Theme
    {
        get => values.TryGetValue(nameof(Theme), out var value) && value is int theme
            ? (ElementTheme)theme : ElementTheme.Default;
        set => values[nameof(Theme)] = (int)value;
    }

    public long GlobalLimit
    {
        get => values.TryGetValue(nameof(GlobalLimit), out var value) && value is long rate ? rate : 0;
        set => values[nameof(GlobalLimit)] = value;
    }

    public bool MonitorClipboard
    {
        get => values.TryGetValue(nameof(MonitorClipboard), out var value) && value is true;
        set => values[nameof(MonitorClipboard)] = value;
    }

    public bool AllowUncPaths
    {
        get => values.TryGetValue(nameof(AllowUncPaths), out var value) && value is true;
        set => values[nameof(AllowUncPaths)] = value;
    }

    public bool AllowDirectoryReparsePoints
    {
        get => values.TryGetValue(nameof(AllowDirectoryReparsePoints), out var value) && value is true;
        set => values[nameof(AllowDirectoryReparsePoints)] = value;
    }

    public bool StartBrowserDownloads
    {
        get => values.TryGetValue(nameof(StartBrowserDownloads), out var value) && value is true;
        set => values[nameof(StartBrowserDownloads)] = value;
    }

    public string NativeHostPath
    {
        get => values.TryGetValue(nameof(NativeHostPath), out var value) && value is string path ? path : "";
        set => values[nameof(NativeHostPath)] = value;
    }

    public string ExtensionIds
    {
        get => values.TryGetValue(nameof(ExtensionIds), out var value) && value is string ids ? ids : "";
        set => values[nameof(ExtensionIds)] = value;
    }

    public string FfmpegPath
    {
        get => values.TryGetValue(nameof(FfmpegPath), out var value) && value is string path ? path : "";
        set => values[nameof(FfmpegPath)] = value;
    }

    public string YtDlpPath
    {
        get => values.TryGetValue(nameof(YtDlpPath), out var value) && value is string path ? path : "";
        set => values[nameof(YtDlpPath)] = value;
    }

    public DownloadManager.Core.YtDlpBrowserCookies YtDlpCookies
    {
        get => values.TryGetValue(nameof(YtDlpCookies), out var value) && value is int option &&
            Enum.IsDefined((DownloadManager.Core.YtDlpBrowserCookies)option)
                ? (DownloadManager.Core.YtDlpBrowserCookies)option : DownloadManager.Core.YtDlpBrowserCookies.None;
        set => values[nameof(YtDlpCookies)] = (int)value;
    }

    public bool DeleteArchivesAfterExtraction
    {
        get => values.TryGetValue(nameof(DeleteArchivesAfterExtraction), out var value) && value is true;
        set => values[nameof(DeleteArchivesAfterExtraction)] = value;
    }
}

