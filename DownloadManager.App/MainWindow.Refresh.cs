using DownloadManager.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DownloadManager.App;

public sealed partial class MainWindow
{
    private sealed record BrowserRefresh(Guid Id, string Name, long? Size, DateTimeOffset Expires);
    private BrowserRefresh? refreshCapture;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? refreshWindow;
    private Guid? pendingToastRefresh;

    internal async Task ShowRefreshLinkAsync(Guid id)
    {
        if (dialogOpen || closing) return;
        var job = await model.GetDownloadAsync(id);
        if (dialogOpen || closing || job is null || job.IsAdaptive || job.Media is not null ||
            job.Status is not (DownloadStatus.Paused or DownloadStatus.LinkExpired))
            return;
        var title = Path.GetFileName(job.Path);
        var url = new TextBox { Header = "Replacement URL", PlaceholderText = "https://" };
        var error = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
        var confirmation = new CheckBox
        {
            Content = "Verify the saved bytes even though the file identifier differs or is unavailable",
            Visibility = Visibility.Collapsed
        };
        url.TextChanged += (_, _) =>
        {
            confirmation.IsChecked = false;
            confirmation.Visibility = Visibility.Collapsed;
        };
        var description = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 12, Children = { description, url, confirmation, error } };
        var dialog = Dialog("Refresh link", panel, "Replace and resume", "Wait for browser capture", "Cancel");
        dialog.PrimaryButtonClick += async (_, click) =>
        {
            var deferral = click.GetDeferral();
            try
            {
                if (closing) return;
                if (!await model.ReplaceDownloadSourceAsync(id, url.Text.Trim(), confirm: confirmation.IsChecked == true))
                    throw new IOException("The download is no longer available for source replacement.");
                if (refreshCapture?.Id == id) ClearRefreshCapture();
            }
            catch (Exception ex)
            {
                click.Cancel = true;
                if (ex is SourceConfirmationRequiredException) confirmation.Visibility = Visibility.Visible;
                error.Message = ex.Message;
                error.IsOpen = true;
            }
            finally { deferral.Complete(); }
        };
        dialog.SecondaryButtonClick += (_, _) => ArmBrowserRefresh(job, job.OriginalFileName ?? title);
        await ShowDialogAsync(dialog);
    }

    private void ArmBrowserRefresh(DownloadState job, string name)
    {
        ClearRefreshCapture();
        refreshCapture = new(job.Id, name, job.Size, DateTimeOffset.UtcNow.AddMinutes(2));
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) => ClearRefreshCapture();
        RefreshNotice.ActionButton = cancel;
        RefreshNotice.Message = $"Waiting for a browser download matching {name}. Enable automatic interception in the browser extension.";
        RefreshNotice.IsOpen = true;
        refreshWindow = DispatcherQueue.CreateTimer();
        refreshWindow.Interval = TimeSpan.FromMinutes(2);
        refreshWindow.IsRepeating = false;
        refreshWindow.Tick += (_, _) => ClearRefreshCapture();
        refreshWindow.Start();
    }

    private void ClearRefreshCapture()
    {
        refreshCapture = null;
        refreshWindow?.Stop();
        refreshWindow = null;
        RefreshNotice.IsOpen = false;
        RefreshNotice.ActionButton = null;
    }

    private async Task<bool> TryRefreshFromBrowserAsync(BrowserMessage message)
    {
        if (refreshCapture is not { } capture) return false;
        if (capture.Expires <= DateTimeOffset.UtcNow)
        {
            ClearRefreshCapture();
            return false;
        }
        if (!message.IsAutomaticTakeover || message.Adaptive ||
            !string.Equals(message.FileName, capture.Name, StringComparison.OrdinalIgnoreCase) ||
            (message.TotalBytes is > 0 && capture.Size is > 0 && message.TotalBytes != capture.Size))
            return false;

        ClearRefreshCapture();
        try
        {
            async Task<bool> ReplaceAsync(bool confirmed) =>
                await model.ReplaceDownloadSourceAsync(capture.Id, message.Url!, Headers(message), confirmed, message.RequestId);
            bool replaced;
            try { replaced = await ReplaceAsync(false); }
            catch (SourceConfirmationRequiredException)
            {
                ShowFromTray();
                var dialog = Dialog("Verify replacement link", new TextBlock
                {
                    Text = "The browser link matches the size, but its file identifier differs or is unavailable. Verify the saved bytes before replacing the link?",
                    TextWrapping = TextWrapping.Wrap
                }, "Verify and replace", "", "Cancel");
                if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || closing) return true;
                replaced = await ReplaceAsync(true);
            }
            if (!replaced) ShowError("The download is no longer available for source replacement.");
        }
        catch (Exception ex) { ShowError(ex.Message); }
        return true;
    }
}
