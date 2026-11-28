using System.Diagnostics;
using System.Runtime.InteropServices;
using DownloadManager.Core;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace DownloadManager.App;

internal sealed class ToastNotificationService : IDisposable
{
    private bool registered;
    private MainWindow? window;

    public void Register(MainWindow main)
    {
        window = main;
        try
        {
            AppNotificationManager.Default.NotificationInvoked += OnInvoked;
            AppNotificationManager.Default.Register();
            registered = true;
            main.ViewModel.StatusChanged += Notify;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            AppNotificationManager.Default.NotificationInvoked -= OnInvoked;
            Trace.TraceWarning("Windows app notifications are unavailable ({0:X8}).", ex.HResult);
        }
    }

    public void Activate(AppNotificationActivatedEventArgs args)
    {
        if (window is not { } main) return;
        if (!args.Arguments.TryGetValue("action", out var action) ||
            !args.Arguments.TryGetValue("download", out var value) || !Guid.TryParseExact(value, "D", out var id))
            return;
        main.DispatcherQueue.TryEnqueue(() => main.HandleNotificationAction(action, id));
    }

    private void OnInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args) => Activate(args);

    private static AppNotificationButton Button(string label, string action, string id) =>
        new AppNotificationButton(label).AddArgument("action", action).AddArgument("download", id);

    private void Notify(DownloadState state)
    {
        if (!registered || state.Status is not (DownloadStatus.Completed or DownloadStatus.LinkExpired)) return;
        var id = state.Id.ToString("D");
        var completed = state.Status == DownloadStatus.Completed;
        var builder = new AppNotificationBuilder()
            .AddArgument("action", completed ? "focus" : "refresh").AddArgument("download", id)
            .AddText(completed ? "Download complete" : "Download link expired")
            .AddText(Path.GetFileName(state.Path));
        if (completed)
            builder.AddButton(Button("Open File", "open-file", id)).AddButton(Button("Open Folder", "open-folder", id));
        else
            builder.AddButton(Button("Refresh Link", "refresh", id));
        try { AppNotificationManager.Default.Show(builder.BuildNotification()); }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not show Windows notification ({0:X8}).", ex.HResult);
        }
    }

    public void Dispose()
    {
        if (!registered) return;
        registered = false;
        if (window is not null) window.ViewModel.StatusChanged -= Notify;
        window = null;
        AppNotificationManager.Default.NotificationInvoked -= OnInvoked;
        try { AppNotificationManager.Default.Unregister(); }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not unregister Windows notifications ({0:X8}).", ex.HResult);
        }
    }
}
