using DownloadManager.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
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
            .AddSingleton<AppSettings>()
            .AddSingleton(provider =>
            {
                var settings = provider.GetRequiredService<AppSettings>();
                return new DownloadEngine(provider.GetRequiredService<HttpClient>(), Path.Combine(folder, "downloads.db"),
                    pathValidator: new SafePathValidator(settings.AllowUncPaths, settings.AllowDirectoryReparsePoints));
            })
            .AddSingleton<WindowsDownloadActions>()
            .AddSingleton<IDownloadCompletionActions>(provider => provider.GetRequiredService<WindowsDownloadActions>())
            .AddSingleton<DownloadSchedulerService>()
            .AddSingleton<IpcServerService>()
            .AddSingleton<MainViewModel>()
            .AddSingleton<MainWindow>()
            .BuildServiceProvider();

        window = services.GetRequiredService<MainWindow>();
        var main = window;
        var ipc = services.GetRequiredService<IpcServerService>();
        var notifications = new ToastNotificationService();
        var taskbarProgress = new TaskbarProgressService();
        notifications.Register(main);
        services.GetRequiredService<WindowsDownloadActions>().ConfirmPowerAsync = main.ConfirmPowerAsync;
        main.StopIpcAsync = ipc.StopAsync;
        main.DisposeServicesAsync = async () =>
        {
            main.DetachShell();
            taskbarProgress.Dispose();
            notifications.Dispose();
            if (services is not { } provider) return;
            services = null;
            await provider.DisposeAsync();
        };
        instance.Activated += (_, activation) =>
        {
            if (activation.Kind == ExtendedActivationKind.AppNotification && activation.Data is AppNotificationActivatedEventArgs notification)
                notifications.Activate(notification);
            else
                main.DispatcherQueue.TryEnqueue(main.ShowFromTray);
        };
        var activated = AppInstance.GetCurrent().GetActivatedEventArgs();
        main.Activate();
        taskbarProgress.Attach(main, () => main.ViewModel.Downloads);
        main.AttachClipboardMonitor();
        ipc.Start(main.ReceiveBrowserMessageAsync);
        if (activated.Kind == ExtendedActivationKind.AppNotification && activated.Data is AppNotificationActivatedEventArgs toast)
            notifications.Activate(toast);
    }
}

