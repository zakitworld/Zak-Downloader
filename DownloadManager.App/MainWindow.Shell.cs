using System.Diagnostics;
using DownloadManager.Core;
using Microsoft.UI.Xaml.Controls;

namespace DownloadManager.App;

public sealed partial class MainWindow
{
    private readonly ToggleMenuFlyoutItem trayClipboard;
    private ClipboardMonitorService? clipboardMonitor;
    internal MainViewModel ViewModel => model;

    internal void AttachClipboardMonitor()
    {
        clipboardMonitor = new ClipboardMonitorService(DispatcherQueue, SuggestClipboardDownload);
        clipboardMonitor.SetEnabled(model.Settings.MonitorClipboard);
    }

    internal void DetachShell()
    {
        clipboardMonitor?.Dispose();
        clipboardMonitor = null;
        ClearRefreshCapture();
        ClipboardNotice.ActionButton = null;
    }

    private void SetClipboardMonitoring(bool enabled)
    {
        if (closing) return;
        model.Settings.MonitorClipboard = enabled;
        trayClipboard.IsChecked = enabled;
        clipboardMonitor?.SetEnabled(enabled);
        if (!enabled)
        {
            ClipboardNotice.IsOpen = false;
            ClipboardNotice.ActionButton = null;
        }
    }

    private void SuggestClipboardDownload(Uri uri)
    {
        if (closing) return;
        var add = new Button { Content = "Add download" };
        add.Click += async (_, _) =>
        {
            if (dialogOpen || closing) return;
            ClipboardNotice.IsOpen = false;
            ClipboardNotice.ActionButton = null;
            try { await ShowAddAsync(suggestedUrl: uri.AbsoluteUri); }
            catch (Exception ex) { ShowError(ex.Message); }
        };
        ClipboardNotice.Message = "A download link was copied to the clipboard.";
        ClipboardNotice.ActionButton = add;
        ClipboardNotice.IsOpen = true;
    }

    internal async void HandleNotificationAction(string action, Guid id)
    {
        if (closing) return;
        try
        {
            switch (action)
            {
                case "focus":
                    ShowFromTray();
                    break;
                case "refresh":
                    ShowFromTray();
                    pendingToastRefresh = id;
                    ResumePendingRefresh();
                    break;
                case "open-file" or "open-folder":
                    var job = await model.GetDownloadAsync(id);
                    if (closing || job?.Status != DownloadStatus.Completed) return;
                    model.ValidateCompletedFile(job);
                    var path = action == "open-file" ? job.Path : Path.GetDirectoryName(job.Path)!;
                    using (Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })) { }
                    break;
            }
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void ResumePendingRefresh()
    {
        if (closing || dialogOpen || Root.XamlRoot is null || pendingToastRefresh is not { } id) return;
        pendingToastRefresh = null;
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (dialogOpen)
            {
                pendingToastRefresh ??= id;
                return;
            }
            try { await ShowRefreshLinkAsync(id); }
            catch (Exception ex) { ShowError(ex.Message); }
        });
    }
}
