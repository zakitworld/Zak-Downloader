using System.Globalization;
using DownloadManager.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace DownloadManager.App;

public sealed partial class MainWindow
{
    private async void QueuesClicked(object sender, RoutedEventArgs args)
    {
        if (dialogOpen || closing) return;
        try
        {
            var (configuration, results) = await model.Scheduler.GetSettingsAsync();
            if (dialogOpen || closing) return;
            var global = Numeric("Maximum active downloads", configuration.GlobalLimit, 1, 32);
            var host = Numeric("Maximum active downloads per host", configuration.HostLimit, 1, 32);
            var editors = new StackPanel { Spacing = 16 };
            var definitions = new List<Func<QueueDefinition>>();
            void AddEditor(QueueDefinition definition, bool isMain)
            {
                var name = new TextBox { Header = "Queue name", Text = definition.Name, IsReadOnly = isMain };
                var opens = new TextBox { Header = "Daily start (HH:mm)", Text = definition.Opens?.ToString("HH:mm") ?? "" };
                var closes = new TextBox { Header = "Daily stop (HH:mm)", Text = definition.Closes?.ToString("HH:mm") ?? "" };
                var starts = new TextBox { Header = "Earliest start (optional local date and time)",
                    Text = definition.StartsAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "",
                    PlaceholderText = "yyyy-MM-dd HH:mm" };
                var action = new ComboBox { Header = "Completion action", ItemsSource = Enum.GetValues<CompletionAction>(),
                    SelectedItem = definition.Action };
                var panel = new StackPanel { Spacing = 8, Children = { name, opens, closes, starts, action } };
                editors.Children.Add(new Border { Padding = new Thickness(12), Child = panel });
                definitions.Add(() =>
                {
                    DateTimeOffset? start = null;
                    if (!string.IsNullOrWhiteSpace(starts.Text))
                    {
                        if (!DateTimeOffset.TryParseExact(starts.Text.Trim(), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeLocal, out var parsed))
                            throw new ArgumentException("Enter the earliest start as yyyy-MM-dd HH:mm.");
                        start = parsed;
                    }
                    return new(name.Text.Trim(), ParseQueueTime(opens.Text), ParseQueueTime(closes.Text),
                        start, action.SelectedItem is CompletionAction selected ? selected : CompletionAction.None);
                });
            }

            foreach (var definition in configuration.Definitions) AddEditor(definition, definition.Name == QueueDefinition.Main);
            var add = new Button { Content = "Add queue" };
            add.Click += (_, _) => AddEditor(new(""), false);
            var error = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
            var body = new StackPanel { Spacing = 12, Children = { global, host, editors, add, error } };
            foreach (var result in results.Take(8))
                body.Children.Add(new TextBlock { Text = $"{result.Target} · {result.Outcome}", TextWrapping = TextWrapping.Wrap });
            var dialog = Dialog("Scheduler and queues", new ScrollViewer { Content = body, MaxHeight = 500 },
                "Save", "", "Cancel");
            dialog.PrimaryButtonClick += async (_, click) =>
            {
                var deferral = click.GetDeferral();
                try
                {
                    if (closing) return;
                    await model.Scheduler.SetConfigurationAsync(new(checked((int)global.Value), checked((int)host.Value),
                        definitions.Select(read => read()).ToArray()));
                }
                catch (Exception ex)
                {
                    click.Cancel = true;
                    error.Message = ex.Message;
                    error.IsOpen = true;
                }
                finally { deferral.Complete(); }
            };
            await ShowDialogAsync(dialog);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private static TimeOnly? ParseQueueTime(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (TimeOnly.TryParseExact(text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
            return value;
        throw new ArgumentException("Enter daily schedule times as HH:mm.");
    }

    private async void DownloadRightTapped(object sender, RightTappedRoutedEventArgs args)
    {
        if (closing || sender is not FrameworkElement { DataContext: DownloadRow row } element ||
            row.Status is DownloadStatus.Completed or DownloadStatus.VerificationFailed) return;
        args.Handled = true;
        var position = args.GetPosition(element);
        try
        {
            var (configuration, _) = await model.Scheduler.GetSettingsAsync();
            if (closing || element.DataContext != row) return;
            var menu = new MenuFlyout();
            var queues = new MenuFlyoutSubItem { Text = "Move to queue" };
            foreach (var queue in configuration.Definitions)
                queues.Items.Add(MenuCommand(queue.Name, () =>
                    model.Scheduler.ChangeJobAsync(row.Id, job => job with { QueueName = queue.Name, Bypass = false })));
            var priorities = new MenuFlyoutSubItem { Text = "Set priority" };
            foreach (var priority in Enum.GetValues<DownloadPriority>())
                priorities.Items.Add(MenuCommand(priority.ToString(), () =>
                    model.Scheduler.ChangeJobAsync(row.Id, job => job with { Priority = priority })));
            menu.Items.Add(queues);
            menu.Items.Add(priorities);
            if (row.Status is DownloadStatus.LinkExpired or DownloadStatus.Paused && !row.State.IsAdaptive && row.State.Media is null)
                menu.Items.Add(MenuCommand("Refresh link", () => ShowRefreshLinkAsync(row.Id)));
            if (row.Status is DownloadStatus.Paused or DownloadStatus.Queued or DownloadStatus.Failed)
                menu.Items.Add(MenuCommand("Start now (bypass queue window)", () => model.Scheduler.ResumeAsync(row.Id, bypass: true)));
            menu.ShowAt(element, new FlyoutShowOptions { Position = position });
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private MenuFlyoutItem MenuCommand(string label, Func<Task> action)
    {
        var item = new MenuFlyoutItem { Text = label };
        item.Click += async (_, _) =>
        {
            if (closing) return;
            try { await action(); }
            catch (Exception ex) { ShowError(ex.Message); }
        };
        return item;
    }

    internal Task<bool> ConfirmPowerAsync(CompletionAction action, CancellationToken token)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            if (closing || token.IsCancellationRequested)
            {
                result.TrySetResult(false);
                return;
            }
            using var countdown = CancellationTokenSource.CreateLinkedTokenSource(token);
            var label = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var cancel = new Button { Content = "Cancel" };
            var window = new Window
            {
                Title = "Zak Downloader",
                Content = new StackPanel { Padding = new Thickness(20), Spacing = 16, Children = { label, cancel } }
            };
            var closed = false;
            void Closed(object sender, WindowEventArgs args)
            {
                closed = true;
                countdown.Cancel();
                result.TrySetResult(false);
            }
            window.Closed += Closed;
            cancel.Click += (_, _) => window.Close();
            try
            {
                window.AppWindow.Resize(new Windows.Graphics.SizeInt32(420, 200));
                window.Activate();
                for (var seconds = 30; seconds > 0; seconds--)
                {
                    label.Text = $"Queue complete. Windows will {action.ToString().ToLowerInvariant()} in {seconds} seconds.";
                    await Task.Delay(TimeSpan.FromSeconds(1), countdown.Token);
                }
                result.TrySetResult(!closing && !countdown.IsCancellationRequested);
            }
            catch (OperationCanceledException) { result.TrySetResult(false); }
            catch (Exception ex) { result.TrySetException(ex); }
            finally
            {
                window.Closed -= Closed;
                if (!closed) window.Close();
            }
        })) result.TrySetResult(false);
        return result.Task;
    }
}
