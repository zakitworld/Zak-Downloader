using Microsoft.UI.Xaml;
using Windows.Storage;
using System.Text.Json;

namespace DownloadManager.App;

public sealed class AppSettings
{
#if ZAK_XCOPY
    private readonly string settingsPath = Path.Combine(AppDataFolder.GetOrCreate(), "settings.json");
    private readonly IDictionary<string, object> values;

    public AppSettings()
    {
        values = new Dictionary<string, object>();
        try
        {
            if (!File.Exists(settingsPath)) return;
            using var json = JsonDocument.Parse(File.ReadAllText(settingsPath));
            if (json.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (var item in json.RootElement.EnumerateObject())
            {
                var value = item.Value;
                if (value.ValueKind == JsonValueKind.String) values[item.Name] = value.GetString()!;
                else if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) values[item.Name] = value.GetBoolean();
                else if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
                    values[item.Name] = item.Name == nameof(Theme) || item.Name == nameof(YtDlpCookies)
                        ? (object)checked((int)number) : number;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or OverflowException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not restore Zak Downloader settings: {0}", ex.GetType().Name);
        }
    }
#else
    private readonly IDictionary<string, object> values = ApplicationData.Current.LocalSettings.Values;
#endif

    private void Set(string key, object value)
    {
        values[key] = value;
#if ZAK_XCOPY
        var staged = settingsPath + ".tmp";
        File.WriteAllText(staged, JsonSerializer.Serialize(values));
        File.Move(staged, settingsPath, overwrite: true);
#endif
    }

    public string Directory
    {
        get => values.TryGetValue(nameof(Directory), out var value) && value is string path
            ? path : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        set => Set(nameof(Directory), value);
    }

    public ElementTheme Theme
    {
        get => values.TryGetValue(nameof(Theme), out var value) && value is int theme
            ? (ElementTheme)theme : ElementTheme.Default;
        set => Set(nameof(Theme), (int)value);
    }

    public long GlobalLimit
    {
        get => values.TryGetValue(nameof(GlobalLimit), out var value) && value is long rate ? rate : 0;
        set => Set(nameof(GlobalLimit), value);
    }

    public bool MonitorClipboard
    {
        get => values.TryGetValue(nameof(MonitorClipboard), out var value) && value is true;
        set => Set(nameof(MonitorClipboard), value);
    }

    public bool AllowUncPaths
    {
        get => values.TryGetValue(nameof(AllowUncPaths), out var value) && value is true;
        set => Set(nameof(AllowUncPaths), value);
    }

    public bool AllowDirectoryReparsePoints
    {
        get => values.TryGetValue(nameof(AllowDirectoryReparsePoints), out var value) && value is true;
        set => Set(nameof(AllowDirectoryReparsePoints), value);
    }

    public bool StartBrowserDownloads
    {
        get => values.TryGetValue(nameof(StartBrowserDownloads), out var value) && value is true;
        set => Set(nameof(StartBrowserDownloads), value);
    }

    public string NativeHostPath
    {
        get
        {
            if (values.TryGetValue(nameof(NativeHostPath), out var value) && value is string path) return path;
            var bundled = Path.Combine(AppContext.BaseDirectory, "BrowserNativeHost", "DownloadManager.NativeHost.exe");
            return File.Exists(bundled) ? bundled : "";
        }
        set => Set(nameof(NativeHostPath), value);
    }

    public string ExtensionIds
    {
        get => values.TryGetValue(nameof(ExtensionIds), out var value) && value is string ids ? ids : "";
        set => Set(nameof(ExtensionIds), value);
    }

    public string FfmpegPath
    {
        get => values.TryGetValue(nameof(FfmpegPath), out var value) && value is string path ? path : "";
        set => Set(nameof(FfmpegPath), value);
    }

    public string YtDlpPath
    {
        get => values.TryGetValue(nameof(YtDlpPath), out var value) && value is string path ? path : "";
        set => Set(nameof(YtDlpPath), value);
    }

    public DownloadManager.Core.YtDlpBrowserCookies YtDlpCookies
    {
        get => values.TryGetValue(nameof(YtDlpCookies), out var value) && value is int option &&
            Enum.IsDefined((DownloadManager.Core.YtDlpBrowserCookies)option)
                ? (DownloadManager.Core.YtDlpBrowserCookies)option : DownloadManager.Core.YtDlpBrowserCookies.None;
        set => Set(nameof(YtDlpCookies), (int)value);
    }

    public bool DeleteArchivesAfterExtraction
    {
        get => values.TryGetValue(nameof(DeleteArchivesAfterExtraction), out var value) && value is true;
        set => Set(nameof(DeleteArchivesAfterExtraction), value);
    }
}

