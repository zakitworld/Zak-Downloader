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
    private bool closing;
    private bool readyToClose;
    private readonly Queue<BrowserMessage> browserRequests = new();
    private readonly TaskbarIcon tray;
    private DownloadRow? pendingDetails;

    public MainWindow(MainViewModel model)
    {
        this.model = model;
        InitializeComponent();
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
        menu.Items.Add(exit);
        tray = new TaskbarIcon
        {
            ToolTipText = "Zak Downloader",
            IconSource = new BitmapImage(new Uri("ms-appx:///Assets/StoreLogo.png")),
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
    }

    private void Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (readyToClose)
            return;

        args.Cancel = true;
        sender.Hide();
    }

    internal void ShowFromTray()
    {
        if (closing)
            return;
        if (AppWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State == OverlappedPresenterState.Minimized)
            presenter.Restore();
        AppWindow.Show();
        Activate();
    }

    private async void ExitFromTray()
    {
        if (closing)
            return;

        closing = true;
        try { await model.ShutdownAsync(); }
        catch (Exception ex)
        {
            closing = false;
            ShowError(ex.Message);
            return;
        }
        readyToClose = true;
        DispatcherQueue.TryEnqueue(Close);
    }

    private void NavigationChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem { Tag: string tag })
            model.Filter = tag;
    }

    private async void AddClicked(object sender, RoutedEventArgs args) => await ShowAddAsync();

    private async Task ShowAddAsync(BrowserMessage? incoming = null)
    {
        if (dialogOpen)
            return;

        var url = new TextBox { Header = "Download URL", PlaceholderText = "https://", Text = incoming?.Url ?? "" };
        var folder = new TextBox { Header = "Save folder", Text = model.Settings.Directory };
        var name = new TextBox { Header = "File name", PlaceholderText = "Use the name from the server", Text = incoming?.FileName ?? "" };
        var segments = Numeric("Segments", 8, 1, 32);
        var limit = Numeric("Speed limit (KiB/s, 0 for unlimited)", 0);
        var validation = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(url);
        panel.Children.Add(FolderField(folder));
        panel.Children.Add(name);
        panel.Children.Add(segments);
        panel.Children.Add(limit);
        panel.Children.Add(validation);

        using var inspection = new CancellationTokenSource();
        var quality = new ComboBox { Header = "Stream quality", DisplayMemberPath = nameof(StreamQuality.Label),
            HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        var inspect = new Button { Content = "Check stream qualities" };
        var streamStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Insert(panel.Children.Count - 1, inspect);
        panel.Children.Insert(panel.Children.Count - 1, quality);
        panel.Children.Insert(panel.Children.Count - 1, streamStatus);
        var dialog = Dialog("Add download", new ScrollViewer { Content = panel, MaxHeight = 490 },
            "Start now", "Add to queue", "Cancel");
        string? inspectedUrl = null;
        Task<StreamQuality[]>? pending = null;
        var qualities = Array.Empty<StreamQuality>();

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
            if (inspectedUrl == address.AbsoluteUri && pending is null)
                return true;
            if (pending is not null)
                return false;

            inspect.IsEnabled = false;
            url.IsEnabled = false;
            streamStatus.Text = "Checking stream…";
            try
            {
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
                inspect.IsEnabled = true;
                url.IsEnabled = true;
            }
        }

        async Task InspectClickedAsync()
        {
            try
            {
                validation.IsOpen = false;
                await InspectAsync(Address());
            }
            catch (OperationCanceledException) when (inspection.IsCancellationRequested) { }
            catch (Exception ex)
            {
                streamStatus.Text = "";
                validation.Message = ex.Message;
                validation.IsOpen = true;
            }
        }

        inspect.Click += async (_, _) => await InspectClickedAsync();
        if (incoming?.Adaptive == true || Uri.TryCreate(incoming?.Url, UriKind.Absolute, out var browserUri) &&
            IsManifestUrl(browserUri))
            dialog.Opened += async (_, _) => await InspectClickedAsync();
        url.TextChanged += (_, _) =>
        {
            quality.Visibility = Visibility.Collapsed;
            streamStatus.Text = "";
            inspectedUrl = null;
            segments.Header = "Segments";
        };

        async Task Add(ContentDialogButtonClickEventArgs click, bool start)
        {
            var deferral = click.GetDeferral();
            try
            {
                var address = Address();
                var wasInspected = inspectedUrl == address.AbsoluteUri;
                if (!await InspectAsync(address) || (!wasInspected && qualities.Length > 1))
                {
                    click.Cancel = true;
                    return;
                }
                if (!Path.IsPathFullyQualified(folder.Text.Trim()))
                    throw new ArgumentException("Enter an absolute save folder path.");

                var count = double.IsNaN(segments.Value) ? 8 : checked((int)segments.Value);
                await model.AddAsync(new DownloadRequest(address, folder.Text.Trim(), name.Text,
                    count, Rate(limit), RequestHeaders(address),
                    (quality.SelectedItem as StreamQuality)?.Id), start);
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
        await ShowDialogAsync(dialog);
        inspection.Cancel();
    }

    internal Task<BrowserReply> ReceiveBrowserMessageAsync(BrowserMessage message, CancellationToken token)
    {
        if (!Uri.TryCreate(message.Url, UriKind.Absolute, out var url) ||
            url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0 ||
            new[] { message.Cookies, message.UserAgent, message.Authorization, message.Referer, message.Origin }
                .Any(value => value?.Any(char.IsControl) == true))
            return Task.FromResult(new BrowserReply(false, "Invalid HTTP download request."));

        var fileName = message.FileName;
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 240 ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            fileName = null;

        var completion = new TaskCompletionSource<BrowserReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var normalized = message with { Url = url.AbsoluteUri, FileName = fileName };
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (token.IsCancellationRequested || closing || browserRequests.Count >= 32)
            {
                completion.TrySetResult(new BrowserReply(false, "The app is busy."));
                return;
            }
            browserRequests.Enqueue(normalized);
            completion.TrySetResult(new BrowserReply(true));
            ProcessBrowserRequests();
        }))
            completion.TrySetResult(new BrowserReply(false, "The app is closing."));
        return completion.Task.WaitAsync(token);
    }

    private bool processingBrowserRequests;

    private async void ProcessBrowserRequests()
    {
        if (processingBrowserRequests || dialogOpen || closing || Root.XamlRoot is null)
            return;

        processingBrowserRequests = true;
        try
        {
            while (!dialogOpen && !closing && browserRequests.TryDequeue(out var request))
            {
                try
                {
                    if (model.Settings.StartBrowserDownloads && !request.Adaptive && !IsManifestUrl(new Uri(request.Url!)))
                        await model.AddAsync(new DownloadRequest(new Uri(request.Url!), model.Settings.Directory,
                            request.FileName, Headers: Headers(request)), true);
                    else
                    {
                        ShowFromTray();
                        await ShowAddAsync(request);
                    }
                }
                catch (Exception ex) { ShowError(ex.Message); }
            }
        }
        finally { processingBrowserRequests = false; }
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
        panel.Children.Add(ffmpeg);
        panel.Children.Add(autoStart);
        panel.Children.Add(hostPath);
        panel.Children.Add(extensionIds);
        panel.Children.Add(register);
        panel.Children.Add(validation);
        var dialog = Dialog("Settings", new ScrollViewer
        {
            Content = panel, MaxHeight = 460, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        }, "Save", "", "Cancel");
        dialog.PrimaryButtonClick += (_, click) =>
        {
            try
            {
                if (!Path.IsPathFullyQualified(folder.Text.Trim()))
                    throw new ArgumentException("Enter an absolute save folder path.");
                var executable = ffmpeg.Text.Trim().Trim('"');
                if (executable.Length > 0 && (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)))
                    throw new ArgumentException("Enter the full path to an existing FFmpeg executable.");
                model.SetFfmpegPath(executable);
                model.Settings.StartBrowserDownloads = autoStart.IsOn;
                model.ApplySettings(folder.Text.Trim(), Rate(limit), (ElementTheme)theme.SelectedIndex);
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
    }

    private async void DeleteClicked(object sender, RoutedEventArgs args)
    {
        if (model.Selected is not { } row || dialogOpen)
            return;

        var dialog = Dialog("Remove download",
            new TextBlock { Text = row.Status == DownloadStatus.Completed
                ? $"Remove {row.FileName} from the download list? The saved file will stay on disk."
                : $"Remove {row.FileName} from the download list and discard any partial data?",
                TextWrapping = TextWrapping.Wrap }, "Remove", "", "Cancel");
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary)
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
        dialogOpen = true;
        try { return await dialog.ShowAsync(); }
        catch (Exception ex)
        {
            ShowError(ex.Message);
            return ContentDialogResult.None;
        }
        finally
        {
            dialogOpen = false;
            if (browserRequests.Count > 0)
                DispatcherQueue.TryEnqueue(ProcessBrowserRequests);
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

