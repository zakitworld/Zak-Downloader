using System.Text.Json;
using System.Text.RegularExpressions;
using DownloadManager.Core;
using Microsoft.Win32;
using Windows.ApplicationModel;

namespace DownloadManager.App;

internal static class BrowserRegistration
{
    public static void Register(string executable, string extensionIds)
    {
        var path = Path.GetFullPath(executable.Trim().Trim('"'));
        if (!File.Exists(path) || !Path.GetFileName(path).Equals("DownloadManager.NativeHost.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Select the published DownloadManager.NativeHost.exe file.");

        var ids = extensionIds.Split([',', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Distinct().ToArray();
        if (ids.Length == 0 || ids.Any(id => !Regex.IsMatch(id, "^[a-p]{32}$")))
            throw new ArgumentException("Enter the 32-character extension ID from your browser.");

        var directory = BrowserProtocol.RegistrationFolder;
        Directory.CreateDirectory(directory);
        var manifest = Path.Combine(directory, BrowserProtocol.HostName + ".json");
        var data = JsonSerializer.Serialize(new
        {
            name = BrowserProtocol.HostName,
            description = "Zak Downloader browser bridge",
            path,
            type = "stdio",
            allowed_origins = ids.Select(id => $"chrome-extension://{id}/").ToArray()
        }, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(manifest, data);
#if ZAK_XCOPY
        var application = "exe:" + (Environment.ProcessPath ?? throw new IOException("Could not locate Zak Downloader."));
#else
        var application = Package.Current.Id.FamilyName + "!App";
#endif
        File.WriteAllText(Path.Combine(directory, "app-id.txt"), application);

        foreach (var browser in new[] { @"Google\Chrome", @"Microsoft\Edge", @"BraveSoftware\Brave-Browser" })
        {
            using var key = Registry.CurrentUser.CreateSubKey($@"Software\{browser}\NativeMessagingHosts\{BrowserProtocol.HostName}");
            key.SetValue("", manifest, RegistryValueKind.String);
        }
    }
}

