using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DownloadManager.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace DownloadManager.App;

public sealed partial class BatchImportDialog : ContentDialog
{
    private readonly MainViewModel model;
    private readonly nint handle;
    private readonly CancellationTokenSource lifetime = new();
    private readonly ObservableCollection<Row> rows = [];
    private bool busy;

    internal BatchImportDialog(MainViewModel model, nint handle, SchedulerConfiguration configuration)
    {
        this.model = model;
        this.handle = handle;
        InitializeComponent();
        Items.ItemsSource = rows;
        QueueName.ItemsSource = configuration.Definitions.Select(queue => queue.Name).ToArray();
        QueueName.SelectedItem = QueueDefinition.Main;
        IsPrimaryButtonEnabled = false;
    }

    private void InputChanged(object sender, RoutedEventArgs args)
    {
        rows.Clear();
        IsPrimaryButtonEnabled = false;
        if (LoadFile is not null && Mode is not null) LoadFile.IsEnabled = Mode.SelectedIndex == 0 && !busy;
    }

    private async void ImportFile(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".txt");
            InitializeWithWindow.Initialize(picker, handle);
            if (await picker.PickSingleFileAsync() is not { } file || lifetime.IsCancellationRequested) return;
            if ((await file.GetBasicPropertiesAsync()).Size > 1024 * 1024)
                throw new IOException("The URL list must be 1 MiB or smaller.");
            Input.Text = await FileIO.ReadTextAsync(file);
        }
        catch (Exception ex) { Report(ex.Message, isError: true); }
    }

    private async void PreviewUrls(object sender, RoutedEventArgs args)
    {
        if (busy) return;
        SetBusy(true);
        rows.Clear();
        try
        {
            var urls = Mode.SelectedIndex == 1 ? BatchUrlGenerator.Expand(Input.Text) : BatchUrlGenerator.ParseLines(Input.Text);
            Report($"Checking {urls.Count} URLs…");
            using var slots = new SemaphoreSlim(4);
            var token = lifetime.Token;
            async Task<BatchDownloadPreview> Probe(Uri url)
            {
                await slots.WaitAsync(token);
                try { return await model.PreviewDownloadAsync(url, model.Settings.Directory, token); }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    return new(url, "Unavailable", null, null, null, false, ex.Message);
                }
                finally { slots.Release(); }
            }
            foreach (var result in await Task.WhenAll(urls.Select(Probe))) rows.Add(new Row(result));
            Report($"{rows.Count(row => row.Editable)} of {rows.Count} URLs ready to add.");
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Report(ex.Message, isError: true); }
        finally { SetBusy(false); }
    }

    private async void AddSelected(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        args.Cancel = true;
        SetBusy(true);
        try
        {
            var selected = rows.Where(row => row.Editable && row.Checked).ToArray();
            if (selected.Length == 0) throw new ArgumentException("Check at least one item.");
            if (selected.Any(row => row.Preview.Duplicate is not null && row.Choice < 0))
                throw new ArgumentException("Choose an action for every selected duplicate.");
            var queue = QueueName.SelectedItem as string ?? QueueDefinition.Main;
            var admitted = 0;
            foreach (var row in selected)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                try
                {
                    var item = row.Preview;
                    if (item.Duplicate is { } existing && row.Choice == 0)
                        await model.UseExistingAsync(existing);
                    else
                        await model.AddAsync(new(item.Url, model.Settings.Directory, item.FileName,
                            Queue: new(queue), Media: item.Media, DuplicatePolicy: row.Choice switch
                            {
                                1 => DuplicatePolicy.Rename,
                                2 => DuplicatePolicy.Overwrite,
                                _ => DuplicatePolicy.Ask
                            }, ExpectedDuplicateId: item.Duplicate?.Id), start: true);
                    row.MarkAdded();
                    admitted++;
                }
                catch (DuplicateDownloadException duplicate) { row.UpdateDuplicate(duplicate); }
                catch (Exception ex) when (!lifetime.IsCancellationRequested) { row.SetMessage(ex.Message); }
            }
            args.Cancel = admitted != selected.Length;
            if (args.Cancel) Report($"{admitted} added. Review the remaining selected items.", isError: true);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Report(ex.Message, isError: true); }
        finally
        {
            SetBusy(false);
            deferral.Complete();
        }
    }

    private void SetBusy(bool value)
    {
        busy = value;
        Input.IsEnabled = Mode.IsEnabled = Preview.IsEnabled = QueueName.IsEnabled = !value;
        LoadFile.IsEnabled = !value && Mode.SelectedIndex == 0;
        IsPrimaryButtonEnabled = !value && rows.Any(row => row.Editable);
    }

    private void Report(string message, bool isError = false)
    {
        Feedback.Severity = isError ? InfoBarSeverity.Error : InfoBarSeverity.Informational;
        Feedback.Message = message;
        Feedback.IsOpen = true;
    }

    private void OnClosed(ContentDialog sender, ContentDialogClosedEventArgs args) => lifetime.Cancel();

    public sealed class Row(BatchDownloadPreview preview) : ObservableObject
    {
        private bool selected = preview.Error is null;
        private int choice = -1;
        private bool added;
        private string? message;
        public BatchDownloadPreview Preview { get; private set; } = preview;
        public string Name => Preview.FileName;
        public string Description => message ?? Preview.Error ?? (Preview.Size is { } size
            ? $"{size / 1048576d:0.##} MiB · {Preview.Url}" : Preview.Url.AbsoluteUri);
        public bool Editable => !added && Preview.Error is null;
        public bool Checked { get => selected; set => SetProperty(ref selected, value); }
        public int Choice { get => choice; set => SetProperty(ref choice, value); }
        public Visibility DuplicateVisibility => Editable && Preview.Duplicate is not null ? Visibility.Visible : Visibility.Collapsed;
        public string[] Choices => Preview.CanOverwrite
            ? ["Resume / Open Existing", "Download Again (Auto-Rename)", "Overwrite Existing"]
            : ["Resume / Open Existing", "Download Again (Auto-Rename)"];

        public void UpdateDuplicate(DuplicateDownloadException duplicate)
        {
            Preview = Preview with { Duplicate = duplicate.Existing, CanOverwrite = duplicate.CanOverwrite };
            Choice = -1;
            message = "A matching download exists.";
            OnPropertyChanged(string.Empty);
        }

        public void MarkAdded()
        {
            added = true;
            Checked = false;
            message = "Accepted";
            OnPropertyChanged(string.Empty);
        }

        public void SetMessage(string value)
        {
            message = value;
            OnPropertyChanged(nameof(Description));
        }
    }
}
