using DownloadManager.Core;
using H.NotifyIcon;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace DownloadManager.App;

public sealed partial class MainWindow : Window
{
    private readonly MainViewModel model;
    private bool dialogOpen;
    private ContentDialog? activeDialog;
    private volatile bool closing;
    private bool shutdownInProgress;
    private bool readyToClose;
    private readonly Queue<BrowserMessage> browserRequests = new();
    private readonly Dictionary<string, TaskCompletionSource<BrowserReply>> browserDecisions = new();
    private ContentDialog? browserDialog;
    private bool rejectingBrowserRequests;
    private Task browserRejection = Task.CompletedTask;
    private Task browserProcessing = Task.CompletedTask;
    internal Func<Task>? StopIpcAsync { get; set; }
    internal Func<Task>? DisposeServicesAsync { get; set; }
    private readonly TaskbarIcon tray;
    private DownloadRow? pendingDetails;

    public MainWindow(MainViewModel model)
    {
        this.model = model;
        InitializeComponent();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        SystemBackdrop = new MicaBackdrop();
        Root.DataContext = model;
        Root.RequestedTheme = model.Settings.Theme;
        Root.SelectedItem = AllDownloads;
        Root.Loaded += Initialize;
        model.Error += ShowError;
        model.DownloadStarted += DownloadStarted;
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.IsEmpty))
                EmptyState.Visibility = model.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        };
        var open = new MenuFlyoutItem { Text = "Open Zak Downloader", Command = new CommunityToolkit.Mvvm.Input.RelayCommand(ShowFromTray) };
        var exit = new MenuFlyoutItem { Text = "Exit Zak Downloader", Command = new CommunityToolkit.Mvvm.Input.RelayCommand(ExitFromTray) };
        var menu = new MenuFlyout();
        menu.Items.Add(open);
        trayClipboard = new ToggleMenuFlyoutItem { Text = "Monitor clipboard for download links", IsChecked = model.Settings.MonitorClipboard };
        trayClipboard.Click += (_, _) => SetClipboardMonitoring(trayClipboard.IsChecked);
        menu.Items.Add(trayClipboard);
        menu.Items.Add(exit);
        tray = new TaskbarIcon
        {
            ToolTipText = "Zak Downloader",
            IconSource = new BitmapImage(new Uri("ms-appx:///Assets/AppIcon.ico")),
            ContextFlyout = menu,
            ContextMenuMode = ContextMenuMode.PopupMenu,
            LeftClickCommand = new CommunityToolkit.Mvvm.Input.RelayCommand(ShowFromTray)
        };
        tray.ForceCreate(false);
        Closed += (_, _) => tray.Dispose();
        AppWindow.Closing += Closing;
    }

    private async void Initialize(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= Initialize;
        await model.InitializeAsync(DispatcherQueue);
        ProcessBrowserRequests();
        ResumePendingRefresh();
    }

    private async void Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (readyToClose)
            return;

        args.Cancel = true;
        sender.Hide();
        await RejectBrowserRequestsAsync();
    }

    internal void ShowFromTray()
    {
        if (shutdownInProgress)
            return;
        if (AppWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State == OverlappedPresenterState.Minimized)
            presenter.Restore();
        AppWindow.Show();
        Activate();
    }

    private async void ExitFromTray()
    {
        if (shutdownInProgress)
            return;

        shutdownInProgress = true;
        closing = true;
        try
        {
            await model.CloseAdmissionsAsync();
            var drain = StopIpcAsync?.Invoke() ?? Task.CompletedTask;
            await RejectBrowserRequestsAsync();
            if (browserDialog is null) activeDialog?.Hide();
            await drain;
            await browserProcessing;
            await model.ShutdownAsync();
        }
        catch (Exception ex)
        {
            shutdownInProgress = false;
            ShowError(ex.Message);
            return;
        }
        try
        {
            if (DisposeServicesAsync is { } dispose) await dispose();
        }
        catch (Exception ex) { ShowError(ex.Message); }
        readyToClose = true;
        DispatcherQueue.TryEnqueue(Close);
    }

    private void NavigationChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem { Tag: string tag })
            model.Filter = tag;
    }

    private async void AddClicked(object sender, RoutedEventArgs args)
    {
        try { await ShowAddAsync(); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async Task ShowAddAsync(BrowserMessage? incoming = null, string? suggestedUrl = null)
    {
        if (dialogOpen || closing)
            return;
        var (configuration, _) = await model.Scheduler.GetSettingsAsync();
        if (dialogOpen || closing) return;

        var url = new TextBox { Header = "Download URL", PlaceholderText = "https://", Text = incoming?.Url ?? suggestedUrl ?? "" };
        var folder = new TextBox { Header = "Save folder", Text = model.Settings.Directory };
        var name = new TextBox { Header = "File name", PlaceholderText = "Use the name from the server", Text = incoming?.FileName ?? "" };
        var segments = Numeric("Segments", 8, 1, 32);
        var limit = Numeric("Speed limit (KiB/s, 0 for unlimited)", 0);
        var queueName = new ComboBox { Header = "Queue", ItemsSource = configuration.Definitions.Select(queue => queue.Name),
            SelectedItem = QueueDefinition.Main };
        var priority = new ComboBox { Header = "Priority", ItemsSource = Enum.GetValues<DownloadPriority>(),
            SelectedItem = DownloadPriority.Normal };
        var action = new ComboBox { Header = "After download", ItemsSource = new[] { "Use queue action" }
            .Concat(Enum.GetValues<CompletionAction>().Where(value => !DownloadSchedulerService.IsPower(value))
                .Select(value => value.ToString())), SelectedIndex = 0 };
        var checksum = new TextBox { Header = "Expected SHA-256 (optional)", Visibility = Visibility.Collapsed };
        action.SelectionChanged += (_, _) => checksum.Visibility =
            Equals(action.SelectedItem, nameof(CompletionAction.VerifyChecksum)) ? Visibility.Visible : Visibility.Collapsed;
        var validation = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
        var installProgress = new ProgressBar { Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed };
        var log = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 150 };
        var copyLog = new Button { Content = "Copy details" };
        copyLog.Click += (_, _) =>
        {
            var clipboardData = new Windows.ApplicationModel.DataTransfer.DataPackage();
            clipboardData.SetText(log.Text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(clipboardData);
        };
        var technicalDetails = new Expander
        {
            Header = "Technical Details", Visibility = Visibility.Collapsed,
            Content = new StackPanel { Spacing = 6, Children = { log, copyLog } }
        };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(url);
        panel.Children.Add(FolderField(folder));
        panel.Children.Add(name);
        panel.Children.Add(segments);
        panel.Children.Add(limit);
        panel.Children.Add(queueName);
        panel.Children.Add(priority);
        panel.Children.Add(action);
        panel.Children.Add(checksum);
        panel.Children.Add(validation);

        using var inspection = new CancellationTokenSource();
        var quality = new ComboBox { Header = "Stream quality", DisplayMemberPath = nameof(StreamQuality.Label),
            HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        var inspect = new Button { Content = "Check stream qualities" };
        var fetchMedia = new Button { Content = "Fetch Media Formats (yt-dlp)" };
        var mediaFormats = new ComboBox { Header = "Media format", DisplayMemberPath = nameof(MediaChoice.Label),
            HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        var duplicateChoices = new ComboBox { Header = "Duplicate action", Visibility = Visibility.Collapsed };
        var streamStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Insert(panel.Children.Count - 1, inspect);
        panel.Children.Insert(panel.Children.Count - 1, fetchMedia);
        panel.Children.Insert(panel.Children.Count - 1, quality);
        panel.Children.Insert(panel.Children.Count - 1, mediaFormats);
        panel.Children.Insert(panel.Children.Count - 1, streamStatus);
        panel.Children.Insert(panel.Children.Count - 1, duplicateChoices);
        panel.Children.Add(installProgress);
        panel.Children.Add(technicalDetails);
        var dialog = Dialog("Add download", new ScrollViewer { Content = panel, MaxHeight = 490 },
            "Add to queue", "Add paused", "Cancel");
        string? inspectedUrl = null;
        Task<StreamQuality[]>? pending = null;
        var qualities = Array.Empty<StreamQuality>();
        var useMedia = incoming?.MediaPage == true;
        var probing = false;
        var installingTool = false;
        DuplicateDownloadException? duplicate = null;

        Uri Address()
        {
            if (!Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out var address) ||
                address.Scheme is not ("http" or "https") || address.UserInfo.Length != 0 ||
                string.IsNullOrEmpty(address.Host))
                throw new ArgumentException("Enter a valid HTTP or HTTPS URL.");
            return address;
        }

        DownloadHeaders? RequestHeaders(Uri address) =>
            incoming is not null && address.AbsoluteUri == incoming.Url ? Headers(incoming) : null;

        async Task<bool> InspectAsync(Uri address)
        {
            if (probing || installingTool) return false;
            if (inspectedUrl == address.AbsoluteUri && pending is null)
                return true;

            probing = true;
            inspect.IsEnabled = false;
            fetchMedia.IsEnabled = false;
            url.IsEnabled = false;
            streamStatus.Text = "Checking stream…";
            try
            {
                if (useMedia || YtDlpService.IsKnownMediaPage(address))
                {
                    model.FindTool(MediaTool.YtDlp);
                    model.FindTool(MediaTool.Ffmpeg);
                    var media = await model.ProbeMediaAsync(address, RequestHeaders(address), inspection.Token);
                    mediaFormats.ItemsSource = MediaChoices(media);
                    mediaFormats.SelectedIndex = 0;
                    mediaFormats.Visibility = Visibility.Visible;
                    quality.Visibility = Visibility.Collapsed;
                    qualities = [];
                    if (string.IsNullOrEmpty(name.Text)) name.Text = SafePathValidator.SuggestedName(media.Title);
                    streamStatus.Text = media.Duration is > 0 and < 315360000
                        ? $"Duration: {TimeSpan.FromSeconds(media.Duration.Value):g}" : "";
                    inspectedUrl = address.AbsoluteUri;
                    return true;
                }
                pending = model.InspectStreamAsync(address, RequestHeaders(address), inspection.Token);
                try { qualities = await pending; }
                catch (HttpRequestException) when (incoming?.Adaptive != true && !IsManifestUrl(address))
                {
                    qualities = [];
                }

                quality.ItemsSource = qualities;
                quality.SelectedIndex = qualities.Length == 0 ? -1 : 0;
                quality.Visibility = qualities.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
                var adaptive = qualities.Length > 0;
                if (adaptive) model.FindTool(MediaTool.Ffmpeg);
                segments.Header = adaptive ? "Parallel media workers" : "Segments";
                streamStatus.Text = adaptive ? "Output format: MP4" : "";
                if (adaptive && !string.IsNullOrWhiteSpace(name.Text))
                    name.Text = Path.ChangeExtension(name.Text, ".mp4");
                inspectedUrl = address.AbsoluteUri;
                return true;
            }
            finally
            {
                pending = null;
                probing = false;
                inspect.IsEnabled = true;
                fetchMedia.IsEnabled = true;
                url.IsEnabled = true;
            }
        }

        async Task InspectClickedAsync()
        {
            try
            {
                validation.ActionButton = null;
                validation.IsOpen = false;
                technicalDetails.Visibility = Visibility.Collapsed;
                technicalDetails.IsExpanded = false;
                log.Text = "";
                await InspectAsync(Address());
            }
            catch (OperationCanceledException) when (inspection.IsCancellationRequested) { }
            catch (ToolNotFoundException ex) { OfferToolInstall(ex); }
            catch (YtDlpCommandException ex) { ShowYtDlpFailure(ex); }
            catch (Exception ex)
            {
                streamStatus.Text = "";
                validation.Message = ex.Message;
                validation.IsOpen = true;
            }
        }

        void ShowYtDlpFailure(YtDlpCommandException failure)
        {
            streamStatus.Text = "";
            validation.ActionButton = null;
            if (failure.NeedsRuntime) OfferToolInstall(new ToolNotFoundException(MediaTool.Deno));
            validation.Severity = InfoBarSeverity.Error;
            validation.Message = failure.Message;
            if (failure.AuthenticationChallenge && model.Settings.YtDlpCookies == YtDlpBrowserCookies.None &&
                Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out var page) && YtDlpService.IsYouTube(page))
                validation.Message += " You can enable browser cookies in Tools / Dependencies and retry.";
            validation.IsOpen = true;
            log.Text = failure.TechnicalDetails;
            technicalDetails.IsExpanded = false;
            technicalDetails.Visibility = Visibility.Visible;
        }

        void OfferToolInstall(ToolNotFoundException missing)
        {
            streamStatus.Text = "";
            var button = new Button { Content = missing.Tool switch
            {
                MediaTool.YtDlp => "Install yt-dlp Automatically",
                MediaTool.Deno => "Install Deno Automatically",
                _ => "Install FFmpeg Automatically"
            } };
            validation.Severity = InfoBarSeverity.Error;
            validation.Message = missing.Message;
            validation.ActionButton = button;
            validation.IsOpen = true;
            button.Click += async (_, _) =>
            {
                if (installingTool || probing || closing) return;
                installingTool = true;
                button.IsEnabled = inspect.IsEnabled = fetchMedia.IsEnabled = url.IsEnabled = false;
                dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
                validation.Severity = InfoBarSeverity.Informational;
                installProgress.Value = 0;
                installProgress.Visibility = Visibility.Visible;
                var installed = false;
                try
                {
                    var required = new List<MediaTool> { missing.Tool };
                    if (missing.Tool == MediaTool.YtDlp)
                    {
                        try { model.FindTool(MediaTool.Ffmpeg); }
                        catch (ToolNotFoundException) { required.Add(MediaTool.Ffmpeg); }
                    }
                    for (var i = 0; i < required.Count; i++)
                    {
                        var tool = required[i];
                        var offset = i * 100d;
                        validation.Message = tool switch
                        {
                            MediaTool.YtDlp => "Installing yt-dlp…",
                            MediaTool.Deno => "Installing Deno…",
                            _ => "Installing FFmpeg and FFprobe…"
                        };
                        await model.InstallToolAsync(tool, new Progress<double>(value =>
                            installProgress.Value = (offset + value) / required.Count), inspection.Token);
                    }
                    installed = true;
                    inspectedUrl = null;
                }
                catch (OperationCanceledException) when (inspection.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    validation.Severity = InfoBarSeverity.Error;
                    validation.Message = ex.Message;
                }
                finally
                {
                    installingTool = false;
                    button.IsEnabled = inspect.IsEnabled = fetchMedia.IsEnabled = url.IsEnabled = true;
                    dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = true;
                    installProgress.Visibility = Visibility.Collapsed;
                }
                if (installed && !closing && !inspection.IsCancellationRequested) await InspectClickedAsync();
            };
        }

        inspect.Click += async (_, _) => await InspectClickedAsync();
        fetchMedia.Click += async (_, _) =>
        {
            useMedia = true;
            inspectedUrl = null;
            await InspectClickedAsync();
        };
        if (incoming?.Adaptive == true || useMedia || Uri.TryCreate(url.Text, UriKind.Absolute, out var initialUri) &&
            (IsManifestUrl(initialUri) || YtDlpService.IsKnownMediaPage(initialUri)))
            dialog.Opened += async (_, _) => await InspectClickedAsync();
        void ClearDuplicate()
        {
            duplicate = null;
            duplicateChoices.SelectedIndex = -1;
            duplicateChoices.Visibility = Visibility.Collapsed;
        }
        name.TextChanged += (_, _) => ClearDuplicate();
        folder.TextChanged += (_, _) => ClearDuplicate();
        mediaFormats.SelectionChanged += (_, _) => ClearDuplicate();
        url.TextChanged += async (_, _) =>
        {
            quality.Visibility = Visibility.Collapsed;
            mediaFormats.Visibility = Visibility.Collapsed;
            mediaFormats.ItemsSource = null;
            streamStatus.Text = "";
            inspectedUrl = null;
            useMedia = false;
            ClearDuplicate();
            technicalDetails.Visibility = Visibility.Collapsed;
            log.Text = "";
            segments.Header = "Segments";
            var text = url.Text.Trim();
            if (!Uri.TryCreate(text, UriKind.Absolute, out var changed) || !YtDlpService.IsKnownMediaPage(changed)) return;
            try
            {
                await Task.Delay(550, inspection.Token);
                if (dialogOpen && text == url.Text.Trim() && inspectedUrl != changed.AbsoluteUri)
                    await InspectClickedAsync();
            }
            catch (OperationCanceledException) { }
        };

        async Task Add(ContentDialogButtonClickEventArgs click, bool start)
        {
            var deferral = click.GetDeferral();
            try
            {
                if (closing) return;
                var address = Address();
                var wasInspected = inspectedUrl == address.AbsoluteUri;
                if (!await InspectAsync(address) || (!wasInspected && qualities.Length > 1))
                {
                    click.Cancel = true;
                    return;
                }
                if (!Path.IsPathFullyQualified(folder.Text.Trim()))
                    throw new ArgumentException("Enter an absolute save folder path.");
                if (duplicate is { } match && duplicateChoices.SelectedIndex == 0)
                {
                    await model.UseExistingAsync(match.Existing, incoming?.RequestId);
                    return;
                }
                if (duplicate is not null && duplicateChoices.SelectedIndex < 0)
                    throw new ArgumentException("Choose how to handle the duplicate download.");

                var count = double.IsNaN(segments.Value) ? 8 : checked((int)segments.Value);
                var request = new DownloadRequest(address, folder.Text.Trim(), name.Text,
                    count, Rate(limit), RequestHeaders(address),
                    (quality.SelectedItem as StreamQuality)?.Id,
                    new QueueAssignment(queueName.SelectedItem as string ?? QueueDefinition.Main,
                        priority.SelectedItem is DownloadPriority selected ? selected : DownloadPriority.Normal,
                        Action: Enum.TryParse<CompletionAction>(action.SelectedItem as string, out var selectedAction)
                            ? selectedAction : null,
                        ExpectedSha256: checksum.Visibility == Visibility.Visible && checksum.Text.Trim().Length > 0
                            ? checksum.Text.Trim() : null),
                    Media: (mediaFormats.SelectedItem as MediaChoice)?.Selection,
                    DuplicatePolicy: duplicateChoices.SelectedIndex switch
                    {
                        1 => DuplicatePolicy.Rename,
                        2 => DuplicatePolicy.Overwrite,
                        _ => DuplicatePolicy.Ask
                    },
                    ExpectedDuplicateId: duplicate?.Existing.Id);
                if (incoming?.RequestId is { } id)
                {
                    if (closing || rejectingBrowserRequests)
                        return;
                    await model.AcceptTakeoverAsync(id, request, start);
                }
                else
                    await model.AddAsync(request, start);
            }
            catch (ToolNotFoundException ex)
            {
                click.Cancel = true;
                OfferToolInstall(ex);
            }
            catch (YtDlpCommandException ex)
            {
                click.Cancel = true;
                ShowYtDlpFailure(ex);
            }
            catch (DuplicateDownloadException ex)
            {
                click.Cancel = true;
                duplicate = ex;
                duplicateChoices.ItemsSource = ex.CanOverwrite
                    ? new[] { "Resume / Open Existing", "Download Again (Auto-Rename)", "Overwrite Existing" }
                    : new[] { "Resume / Open Existing", "Download Again (Auto-Rename)" };
                duplicateChoices.SelectedIndex = -1;
                duplicateChoices.Visibility = Visibility.Visible;
                validation.Message = $"A matching download exists: {Path.GetFileName(ex.Existing.Path)}.";
                validation.IsOpen = true;
            }
            catch (Exception ex)
            {
                click.Cancel = true;
                validation.Message = ex.Message;
                validation.IsOpen = true;
            }
            finally { deferral.Complete(); }
        }

        dialog.PrimaryButtonClick += async (_, click) => await Add(click, true);
        dialog.SecondaryButtonClick += async (_, click) => await Add(click, false);
        if (incoming is not null) browserDialog = dialog;
        try { await ShowDialogAsync(dialog); }
        finally
        {
            browserDialog = null;
            inspection.Cancel();
        }
    }

    private static BrowserReply TakeoverReply(TakeoverRequest? request) =>
        new(request?.Status == TakeoverStatus.Accepted, Status: request?.Status.ToString(),
            DownloadId: request?.DownloadId);

    internal async Task<BrowserReply> ReceiveBrowserMessageAsync(BrowserMessage message, CancellationToken token)
    {
        if (!Guid.TryParse(message.RequestId, out var requestId))
            return new(false, "A valid takeover request ID is required.", nameof(TakeoverStatus.Rejected));
        var id = requestId.ToString("D");
        if (message.Action == "takeoverStatus")
        {
            var outcome = await model.GetTakeoverStatusAsync(id, token);
            return outcome is null ? new(false, Status: "Unknown") : TakeoverReply(outcome);
        }
        if (message.Action == "rejectTakeover")
            return TakeoverReply(await model.RecordTakeoverAsync(id, DateTimeOffset.UtcNow, reject: true));
        if (closing)
            return TakeoverReply(await model.RecordTakeoverAsync(id, DateTimeOffset.UtcNow, reject: true));

        if (!Uri.TryCreate(message.Url, UriKind.Absolute, out var url) ||
            url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0 ||
            new[] { message.Cookies, message.UserAgent, message.Authorization, message.Referer, message.Origin }
                .Any(value => value?.Any(char.IsControl) == true))
            return TakeoverReply(await model.RecordTakeoverAsync(id, DateTimeOffset.UtcNow, reject: true));

        var now = DateTimeOffset.UtcNow;
        var expires = message.ExpiresUtc ?? (message.IsAutomaticTakeover ? now : now.AddMinutes(2));
        if (expires > now.AddMinutes(2)) expires = now.AddMinutes(2);
        var proposal = await model.RecordTakeoverAsync(id, expires, reject: expires <= now);
        if (proposal.Status != TakeoverStatus.PendingProposal)
            return TakeoverReply(proposal);

        var fileName = message.FileName;
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 240 ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            fileName = null;
        else if (SafePathValidator.SuggestedName(fileName) != fileName)
            fileName = null;

        var completion = new TaskCompletionSource<BrowserReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var normalized = message with { RequestId = id, Url = url.AbsoluteUri, FileName = fileName };
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (closing && token.IsCancellationRequested)
                {
                    completion.TrySetCanceled(token);
                    return;
                }
                if (browserDecisions.TryGetValue(id, out var prior))
                {
                    completion.TrySetResult(await prior.Task);
                    return;
                }
                if (closing || rejectingBrowserRequests || browserRequests.Count >= 32)
                {
                    completion.TrySetResult(TakeoverReply(
                        await model.RecordTakeoverAsync(id, expires, reject: true)));
                    return;
                }
                browserDecisions.Add(id, completion);
                browserRequests.Enqueue(normalized);
                ProcessBrowserRequests();
            }
            catch (Exception ex) { completion.TrySetException(ex); }
        }))
            return TakeoverReply(await model.RecordTakeoverAsync(id, expires, reject: true));
        return await completion.Task.WaitAsync(token);
    }

    private Task RejectBrowserRequestsAsync() =>
        browserRejection.IsCompleted ? browserRejection = RejectPendingBrowserRequestsAsync() : browserRejection;

    private async Task RejectPendingBrowserRequestsAsync()
    {
        if (rejectingBrowserRequests) return;
        rejectingBrowserRequests = true;
        try
        {
            foreach (var id in browserDecisions.Keys.ToArray())
            {
                var outcome = await model.RecordTakeoverAsync(id, DateTimeOffset.UtcNow, reject: true);
                if (browserDecisions.Remove(id, out var decision))
                    decision.TrySetResult(TakeoverReply(outcome));
            }
        }
        catch (Exception ex)
        {
            foreach (var decision in browserDecisions.Values)
                decision.TrySetException(ex);
            browserDecisions.Clear();
            ShowError(ex.Message);
        }
        finally
        {
            browserRequests.Clear();
            rejectingBrowserRequests = false;
            browserDialog?.Hide();
        }
    }

    private void ProcessBrowserRequests()
    {
        if (!browserProcessing.IsCompleted || dialogOpen || closing || rejectingBrowserRequests || Root.XamlRoot is null)
            return;
        browserProcessing = ProcessBrowserQueueAsync();
    }

    private async Task ProcessBrowserQueueAsync()
    {
        while (!dialogOpen && !closing && !rejectingBrowserRequests && browserRequests.TryDequeue(out var request))
        {
            var id = request.RequestId!;
            try
            {
                var proposal = await model.GetTakeoverStatusAsync(id);
                if (proposal?.Status == TakeoverStatus.PendingProposal && !closing &&
                    !rejectingBrowserRequests && browserDecisions.ContainsKey(id))
                {
                        if (await TryRefreshFromBrowserAsync(request)) continue;
                        var url = new Uri(request.Url!);
                    if (model.Settings.StartBrowserDownloads && !request.Adaptive && !request.MediaPage &&
                        !IsManifestUrl(url) && !YtDlpService.IsKnownMediaPage(url))
                    {
                        try
                        {
                            await model.AcceptTakeoverAsync(id, new DownloadRequest(url, model.Settings.Directory,
                                request.FileName, Headers: Headers(request)), start: true);
                        }
                        catch (DuplicateDownloadException)
                        {
                            ShowFromTray();
                            await ShowAddAsync(request);
                        }
                    }
                    else
                    {
                        ShowFromTray();
                        await ShowAddAsync(request);
                    }
                }
            }
            catch (OperationCanceledException) when (closing) { }
            catch (Exception ex) { ShowError(ex.Message); }
            finally
            {
                if (browserDecisions.Remove(id, out var decision))
                {
                    try
                    {
                        decision.TrySetResult(TakeoverReply(
                            await model.RecordTakeoverAsync(id, DateTimeOffset.UtcNow, reject: true)));
                    }
                    catch (Exception ex) { decision.TrySetException(ex); }
                }
            }
        }
    }

    private static DownloadHeaders Headers(BrowserMessage message) =>
        new(message.Cookies, message.Referer, message.UserAgent, message.Authorization, message.Origin);

    private static bool IsManifestUrl(Uri url) =>
        url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
        url.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);

    private async void SettingsClicked(object sender, RoutedEventArgs args)
    {
        if (dialogOpen)
            return;

        var folder = new TextBox { Header = "Default save folder", Text = model.Settings.Directory };
        var limit = Numeric("Global speed limit (KiB/s, 0 for unlimited)", model.Settings.GlobalLimit / 1024d);
        var theme = new ComboBox
        {
            Header = "Appearance",
            ItemsSource = new[] { "System default", "Light", "Dark" },
            SelectedIndex = (int)model.Settings.Theme
        };
        var validation = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(FolderField(folder));
        panel.Children.Add(limit);
        panel.Children.Add(theme);
        var autoStart = new ToggleSwitch { Header = "Start browser downloads automatically",
            IsOn = model.Settings.StartBrowserDownloads };
        var allowUnc = new ToggleSwitch { Header = "Allow UNC download folders", IsOn = model.Settings.AllowUncPaths };
        var allowReparse = new ToggleSwitch { Header = "Allow download folders through junctions or symlinks",
            IsOn = model.Settings.AllowDirectoryReparsePoints };
        var clipboardToggle = new ToggleSwitch { Header = "Monitor clipboard for download links", IsOn = model.Settings.MonitorClipboard };
        var hostPath = new TextBox { Header = "Native host executable", Text = model.Settings.NativeHostPath };
        var extensionIds = new TextBox { Header = "Browser extension IDs", Text = model.Settings.ExtensionIds,
            PlaceholderText = "Separate multiple IDs with commas" };
        var register = new Button { Content = "Register Chrome, Edge and Brave" };
        register.Click += (_, _) =>
        {
            try
            {
                BrowserRegistration.Register(hostPath.Text, extensionIds.Text);
                model.Settings.NativeHostPath = hostPath.Text;
                model.Settings.ExtensionIds = extensionIds.Text;
                validation.Severity = InfoBarSeverity.Success;
                validation.Message = "Native messaging host registered.";
            }
            catch (Exception ex)
            {
                validation.Severity = InfoBarSeverity.Error;
                validation.Message = ex.Message;
            }
            validation.IsOpen = true;
        };
        var ffmpeg = new TextBox { Header = "FFmpeg executable", Text = model.Settings.FfmpegPath,
            PlaceholderText = "Use bundled FFmpeg or search PATH" };
        var ytDlp = new TextBox { Header = "yt-dlp executable", Text = model.Settings.YtDlpPath,
            PlaceholderText = "Use bundled yt-dlp or search PATH" };
        var browserCookies = new ComboBox
        {
            Header = "Use Browser Cookies for yt-dlp",
            ItemsSource = Enum.GetValues<YtDlpBrowserCookies>(),
            SelectedItem = model.Settings.YtDlpCookies
        };
        var toolStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var checkTools = new Button { Content = "Check dependencies" };
        var dependencyProgress = new ProgressBar { Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed };
        var dependencyButtons = new List<Button>();
        var changingTools = false;
        using var tools = new CancellationTokenSource();
        async Task CheckToolsAsync()
        {
            checkTools.IsEnabled = false;
            try
            {
                var results = await Task.WhenAll(
                    YtDlpService.GetFfmpegStatusAsync(ffmpeg.Text.Trim().Trim('"'), tools.Token),
                    new YtDlpService { ConfiguredPath = ytDlp.Text.Trim().Trim('"') }.GetStatusAsync(tools.Token),
                    YtDlpService.GetRuntimeStatusAsync(tools.Token));
                static string Describe(DependencyStatus dependency) =>
                    (dependency.Version ?? dependency.Error ?? "Version unavailable") +
                    (dependency.Path is { } path ? "\n" + path : "");
                toolStatus.Text = $"FFmpeg: {Describe(results[0])}\nyt-dlp: {Describe(results[1])}\nJavaScript runtime: {Describe(results[2])}";
            }
            catch (OperationCanceledException) when (tools.IsCancellationRequested) { }
            finally { checkTools.IsEnabled = true; }
        }
        checkTools.Click += async (_, _) => await CheckToolsAsync();
        StackPanel DependencyField(MediaTool tool, TextBox field)
        {
            var install = new Button { Content = "Download / Install" };
            var update = new Button { Content = "Check for Updates" };
            dependencyButtons.AddRange([install, update]);
            install.Click += async (_, _) => await ChangeDependencyAsync(tool, field, install: true);
            update.Click += async (_, _) => await ChangeDependencyAsync(tool, field, install: false);
            return ToolField(field, install, update);
        }
        async Task ChangeDependencyAsync(MediaTool tool, TextBox? field, bool install)
        {
            if (changingTools || closing) return;
            changingTools = true;
            foreach (var button in dependencyButtons) button.IsEnabled = false;
            try
            {
                var label = tool == MediaTool.YtDlp ? "yt-dlp" : tool == MediaTool.Deno ? "Deno" : "FFmpeg";
                if (install)
                {
                    dependencyProgress.Value = 0;
                    dependencyProgress.Visibility = Visibility.Visible;
                    toolStatus.Text = $"Installing or updating {label}…";
                    var installed = await model.InstallToolAsync(tool,
                        new Progress<double>(value => dependencyProgress.Value = value), tools.Token);
                    if (field is not null) field.Text = installed;
                    await CheckToolsAsync();
                }
                else
                {
                    toolStatus.Text = $"Checking the latest {label} release…";
                    var current = tool == MediaTool.YtDlp
                        ? await new YtDlpService { ConfiguredPath = field?.Text }.GetStatusAsync(tools.Token)
                        : await YtDlpService.GetFfmpegStatusAsync(field?.Text, tools.Token);
                    var latest = await ToolManagerService.Shared.GetLatestVersionAsync(tool, tools.Token);
                    toolStatus.Text = $"{label} latest release: {latest}\nInstalled: {current.Version ?? "Unavailable"}" +
                        (current.Path is { } path ? "\n" + path : "") + "\nUse Download / Install to install or update the managed copy.";
                }
            }
            catch (OperationCanceledException) when (tools.IsCancellationRequested) { }
            catch (Exception ex) { toolStatus.Text = ex.Message; }
            finally
            {
                changingTools = false;
                dependencyProgress.Visibility = Visibility.Collapsed;
                foreach (var button in dependencyButtons) button.IsEnabled = true;
            }
        }
        var deleteArchives = new ToggleSwitch { Header = "Delete ZIP after successful extraction",
            IsOn = model.Settings.DeleteArchivesAfterExtraction };
        panel.Children.Add(new TextBlock { Text = "Tools / Dependencies", FontSize = 18 });
        panel.Children.Add(DependencyField(MediaTool.Ffmpeg, ffmpeg));
        panel.Children.Add(DependencyField(MediaTool.YtDlp, ytDlp));
        var installDeno = new Button { Content = "Install Deno" };
        installDeno.Click += async (_, _) => await ChangeDependencyAsync(MediaTool.Deno, null, install: true);
        dependencyButtons.Add(installDeno);
        panel.Children.Add(installDeno);
        panel.Children.Add(browserCookies);
        panel.Children.Add(checkTools);
        panel.Children.Add(toolStatus);
        panel.Children.Add(dependencyProgress);
        panel.Children.Add(deleteArchives);
        panel.Children.Add(autoStart);
        panel.Children.Add(allowUnc);
        panel.Children.Add(allowReparse);
        panel.Children.Add(clipboardToggle);
        panel.Children.Add(hostPath);
        panel.Children.Add(extensionIds);
        panel.Children.Add(register);
        panel.Children.Add(validation);
        var dialog = Dialog("Settings", new ScrollViewer
        {
            Content = panel, MaxHeight = 460, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        }, "Save", "", "Cancel");
        dialog.Opened += async (_, _) => await CheckToolsAsync();
        dialog.PrimaryButtonClick += (_, click) =>
        {
            try
            {
                if (changingTools)
                {
                    click.Cancel = true;
                    return;
                }
                if (!Path.IsPathFullyQualified(folder.Text.Trim()))
                    throw new ArgumentException("Enter an absolute save folder path.");
                var executable = ffmpeg.Text.Trim().Trim('"');
                var extractor = ytDlp.Text.Trim().Trim('"');
                if (executable.Length > 0 && (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)))
                    throw new ArgumentException("Enter the full path to an existing FFmpeg executable.");
                if (extractor.Length > 0 && (!Path.IsPathFullyQualified(extractor) || !File.Exists(extractor)))
                    throw new ArgumentException("Enter the full path to an existing yt-dlp executable.");
                model.ApplySettings(folder.Text.Trim(), Rate(limit), (ElementTheme)theme.SelectedIndex,
                    allowUnc.IsOn, allowReparse.IsOn);
                model.SetFfmpegPath(executable);
                model.SetMediaTools(extractor, deleteArchives.IsOn);
                model.SetYtDlpCookies(browserCookies.SelectedItem is YtDlpBrowserCookies selectedCookies
                    ? selectedCookies : YtDlpBrowserCookies.None);
                model.Settings.StartBrowserDownloads = autoStart.IsOn;
                SetClipboardMonitoring(clipboardToggle.IsOn);
                Root.RequestedTheme = model.Settings.Theme;
            }
            catch (Exception ex)
            {
                click.Cancel = true;
                validation.Message = ex.Message;
                validation.IsOpen = true;
            }
        };
        await ShowDialogAsync(dialog);
        tools.Cancel();
    }

    private async void DeleteClicked(object sender, RoutedEventArgs args)
    {
        if (model.Selected is not { } row || dialogOpen || closing)
            return;

        var dialog = Dialog("Remove download",
            new TextBlock { Text = row.Status == DownloadStatus.Completed
                ? $"Remove {row.FileName} from the download list? The saved file will stay on disk."
                : $"Remove {row.FileName} from the download list and discard any partial data?",
                TextWrapping = TextWrapping.Wrap }, "Remove", "", "Cancel");
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary && !closing)
            await model.DeleteAsync(row);
    }

    private void DownloadStarted(DownloadRow row)
    {
        if (closing || !AppWindow.IsVisible)
            return;
        if (dialogOpen)
            pendingDetails = row;
        else
            ShowDetails(row);
    }

    private void DownloadDoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        if (model.Selected is { } row && !dialogOpen)
            ShowDetails(row);
    }

    private async void ShowDetails(DownloadRow row)
    {
        var view = new DetailsView { DataContext = row };
        await ShowDialogAsync(Dialog("Download details", view, "", "", "Close"));
    }

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (closing) return ContentDialogResult.None;
        dialogOpen = true;
        activeDialog = dialog;
        try { return await dialog.ShowAsync(); }
        catch (Exception ex)
        {
            ShowError(ex.Message);
            return ContentDialogResult.None;
        }
        finally
        {
            dialogOpen = false;
            activeDialog = null;
            if (browserRequests.Count > 0)
                DispatcherQueue.TryEnqueue(ProcessBrowserRequests);
            ResumePendingRefresh();
            if (!closing && pendingDetails is { } row)
            {
                pendingDetails = null;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!closing && !dialogOpen)
                        ShowDetails(row);
                });
            }
        }
    }

    private ContentDialog Dialog(string title, FrameworkElement content, string primary, string secondary, string close) =>
        new()
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.RequestedTheme,
            Title = title,
            Content = content,
            PrimaryButtonText = primary,
            SecondaryButtonText = secondary,
            CloseButtonText = close,
            DefaultButton = primary.Length == 0 ? ContentDialogButton.Close : ContentDialogButton.Primary
        };

    private Grid FolderField(TextBox folder)
    {
        var field = new Grid { ColumnSpacing = 8 };
        field.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        field.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var browse = new Button { Content = "Browse…", VerticalAlignment = VerticalAlignment.Bottom };
        browse.Click += async (_, _) =>
        {
            try
            {
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
                var selection = await picker.PickSingleFolderAsync();
                if (selection is not null)
                    folder.Text = selection.Path;
            }
            catch (Exception ex) { ShowError(ex.Message); }
        };
        Grid.SetColumn(browse, 1);
        field.Children.Add(folder);
        field.Children.Add(browse);
        return field;
    }

    private static NumberBox Numeric(string label, double value, double min = 0, double max = 1_000_000_000) =>
        new() { Header = label, Value = value, Minimum = min, Maximum = max, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };

    private static long Rate(NumberBox box) => double.IsNaN(box.Value) ? 0 : checked((long)(box.Value * 1024));

    private void ShowError(string message)
    {
        Notice.Message = message;
        Notice.IsOpen = true;
    }
}

