namespace DownloadManager.App;

internal static class AppDataFolder
{
    public static string GetOrCreate()
    {
#if ZAK_XCOPY
        return Directory.CreateDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZakDownloader", "Desktop")).FullName;
#else
        return Windows.Storage.ApplicationData.Current.LocalFolder.Path;
#endif
    }
}
