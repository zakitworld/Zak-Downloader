using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DownloadManager.Core;
using Microsoft.UI.Dispatching;

namespace DownloadManager.App;

public sealed class MainViewModel(DownloadEngine engine, AppSettings settings) : ObservableObject, IDisposable
{
    private readonly Dictionary<Guid, DownloadRow> rows = [];
    private DispatcherQueue? dispatcher;
    private DownloadRow? selected;
    private string filter = "All Downloads";

    public ObservableCollection<DownloadRow> VisibleDownloads { get; } = [];
    public AppSettings Settings => settings;
    public string Filter
    {
        get => filter;
        set { if (SetProperty(ref filter, value)) Refresh(); }
    }

    public DownloadRow? Selected
    {
        get => selected;
        set { if (SetProperty(ref selected, value)) UpdateCommands(); }
    }

    public bool IsEmpty => VisibleDownloads.Count == 0;
    public IAsyncRelayCommand ResumeCommand => resumeCommand ??= new AsyncRelayCommand(
        () => RunAsync(() => engine.ResumeAsync(Selected!.Id)), () => Selected?.Status is
            DownloadStatus.Queued or DownloadStatus.Paused or DownloadStatus.Failed);
    public IAsyncRelayCommand PauseCommand => pauseCommand ??= new AsyncRelayCommand(
        () => RunAsync(() => engine.PauseAsync(Selected!.Id)), () => Selected?.IsActive == true);
    public IAsyncRelayCommand PauseAllCommand => pauseAllCommand ??= new AsyncRelayCommand(
        () => RunAsync(() => engine.PauseAllAsync()), () => rows.Values.Any(row => row.IsActive));
    private IAsyncRelayCommand? resumeCommand;
    private IAsyncRelayCommand? pauseCommand;
    private IAsyncRelayCommand? pauseAllCommand;

    public event Action<string>? Error;
    public event Action<DownloadRow>? DownloadStarted;

    public async Task InitializeAsync(DispatcherQueue queue)
    {
        dispatcher = queue;
        engine.GlobalBytesPerSecond = settings.GlobalLimit;
        engine.FfmpegPath = settings.FfmpegPath;
        engine.ProgressChanged += OnProgress;
        await RunAsync(async () =>
        {
            foreach (var progress in await engine.LoadAsync())
                Apply(progress);
        });
    }

    private void OnProgress(DownloadProgress progress) => dispatcher?.TryEnqueue(() => Apply(progress));

    private void Apply(DownloadProgress progress)
    {
        var created = !rows.TryGetValue(progress.State.Id, out var row);
        row ??= new DownloadRow(progress);
        var oldStatus = row.Status;
        row.Update(progress);
        rows[progress.State.Id] = row;
        if (created || oldStatus != row.Status)
        {
            Synchronize(row);
            UpdateCommands();
            if (row.Status == DownloadStatus.Downloading && oldStatus != row.Status)
                DownloadStarted?.Invoke(row);
        }
    }

    public Task<StreamQuality[]> InspectStreamAsync(Uri url, DownloadHeaders? headers, CancellationToken token) =>
        engine.InspectStreamAsync(url, headers, token);

    public void SetFfmpegPath(string path)
    {
        settings.FfmpegPath = path;
        engine.FfmpegPath = path;
    }

    public async Task AddAsync(DownloadRequest request, bool start)
    {
        var state = await engine.AddAsync(request);
        if (start)
            await engine.ResumeAsync(state.Id);
    }

    public Task DeleteAsync(DownloadRow row) => RunAsync(async () =>
    {
        await engine.DeleteAsync(row.Id);
        rows.Remove(row.Id);
        VisibleDownloads.Remove(row);
        OnPropertyChanged(nameof(IsEmpty));
        UpdateCommands();
    });

    public Task ShutdownAsync() => engine.PauseAllAsync();

    public void ApplySettings(string directory, long limit, Microsoft.UI.Xaml.ElementTheme theme)
    {
        settings.Directory = directory;
        settings.GlobalLimit = limit;
        settings.Theme = theme;
        engine.GlobalBytesPerSecond = limit;
    }

    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { Error?.Invoke(ex.Message); }
    }

    private void UpdateCommands()
    {
        ResumeCommand.NotifyCanExecuteChanged();
        PauseCommand.NotifyCanExecuteChanged();
        PauseAllCommand.NotifyCanExecuteChanged();
    }

    private void Refresh()
    {
        VisibleDownloads.Clear();
        foreach (var row in rows.Values.Reverse().Where(Matches))
            VisibleDownloads.Add(row);
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void Synchronize(DownloadRow row)
    {
        if (Matches(row))
        {
            if (!VisibleDownloads.Contains(row))
                VisibleDownloads.Insert(0, row);
        }
        else
            VisibleDownloads.Remove(row);
        OnPropertyChanged(nameof(IsEmpty));
    }

    private bool Matches(DownloadRow row) => Filter switch
    {
        "All Downloads" => true,
        "Downloading" => row.IsActive,
        "Completed" => row.Status == DownloadStatus.Completed,
        "Paused" => row.Status == DownloadStatus.Paused,
        "Categories" => row.Category != "Other",
        _ => row.Category == Filter
    };

    public void Dispose() => engine.ProgressChanged -= OnProgress;
}

