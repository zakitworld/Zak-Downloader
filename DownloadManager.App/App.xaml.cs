using DownloadManager.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Windows.Storage;

namespace DownloadManager.App;

public partial class App : Application
{
    private ServiceProvider? services;
    private MainWindow? window;

    public App() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var instance = AppInstance.FindOrRegisterForKey("ZakDownloader");
        if (!instance.IsCurrent)
        {
            try { await instance.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs()); }
            finally { Exit(); }
            return;
        }

        var folder = ApplicationData.Current.LocalFolder.Path;
        services = new ServiceCollection()
            .AddSingleton(_ => new HttpClient(new SocketsHttpHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                PooledConnectionLifetime = TimeSpan.FromMinutes(10)
            }) { Timeout = TimeSpan.FromSeconds(45) })
            .AddSingleton(provider => new DownloadEngine(provider.GetRequiredService<HttpClient>(),
                Path.Combine(folder, "downloads.db")))
            .AddSingleton<AppSettings>()
            .AddSingleton<IpcServerService>()
            .AddSingleton<MainViewModel>()
            .AddSingleton<MainWindow>()
            .BuildServiceProvider();

        window = services.GetRequiredService<MainWindow>();
        window.Closed += (_, _) => services?.Dispose();
        var main = window;
        instance.Activated += (_, _) => main.DispatcherQueue.TryEnqueue(main.ShowFromTray);
        main.Activate();
        services.GetRequiredService<IpcServerService>().Start(main.ReceiveBrowserMessageAsync);
    }
}

