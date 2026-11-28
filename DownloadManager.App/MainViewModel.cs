using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DownloadManager.Core;
using Microsoft.UI.Dispatching;

namespace DownloadManager.App;

public sealed class MainViewModel(DownloadEngine engine, AppSettings settings, DownloadSchedulerService scheduler)
    : ObservableObject, IDisposable
{
    private readonly Dictionary<Guid, DownloadRow> rows = [];
    private DispatcherQueue? dispatcher;
    private DownloadRow? selected;
    private string filter = "All Downloads";

    public ObservableCollection<DownloadRow> VisibleDownloads { get; } = [];
    public AppSettings Settings => settings;
    public DownloadSchedulerService Scheduler => scheduler;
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
        () => RunAsync(() => scheduler.ResumeAsync(Selected!.Id)),
        () => Selected?.Status is
            DownloadStatus.Queued or DownloadStatus.Paused or DownloadStatus.Failed);
    public IAsyncRelayCommand PauseCommand => pauseCommand ??= new AsyncRelayCommand(
        () => RunAsync(() => scheduler.PauseAsync(Selected!.Id)), () =>
            Selected is { IsActive: true } or { Status: DownloadStatus.Queued });
    public IAsyncRelayCommand PauseAllCommand => pauseAllCommand ??= new AsyncRelayCommand(
        () => RunAsync(scheduler.PauseAllAsync), () => rows.Values.Any(row => row.IsActive || row.Status == DownloadStatus.Queued));
    private IAsyncRelayCommand? resumeCommand;
    private IAsyncRelayCommand? pauseCommand;
    private IAsyncRelayCommand? pauseAllCommand;

    public event Action<string>? Error;
    public event Action<DownloadRow>? DownloadStarted;
    internal event Action<DownloadState>? StatusChanged;
    internal IEnumerable<DownloadState> Downloads => rows.Values.Select(row => row.State);

    public async Task InitializeAsync(DispatcherQueue queue)
    {
        dispatcher = queue;
        engine.GlobalBytesPerSecond = settings.GlobalLimit;
        engine.FfmpegPath = settings.FfmpegPath;
        engine.MediaExtractor.ConfiguredPath = settings.YtDlpPath;
        engine.MediaExtractor.BrowserCookies = settings.YtDlpCookies;
        scheduler.DeleteArchivesAfterExtraction = settings.DeleteArchivesAfterExtraction;
        engine.ProgressChanged += OnProgress;
        await RunAsync(async () =>
        {
            foreach (var progress in await engine.LoadAsync())
                Apply(progress);
            scheduler.Start();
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
            if (!created && oldStatus != row.Status)
                StatusChanged?.Invoke(progress.State);
        }
    }

    public Task<StreamQuality[]> InspectStreamAsync(Uri url, DownloadHeaders? headers, CancellationToken token) =>
        engine.InspectStreamAsync(url, headers, token);

    public void SetFfmpegPath(string path)
    {
        settings.FfmpegPath = path;
        engine.FfmpegPath = path;
    }

    internal Task<MediaMetadata> ProbeMediaAsync(Uri url, DownloadHeaders? headers, CancellationToken token) =>
        engine.InspectMediaAsync(url, headers, token);

    internal Task<BatchDownloadPreview> PreviewDownloadAsync(Uri url, string directory, CancellationToken token) =>
        engine.PreviewDownloadAsync(url, directory, token);

    internal void SetMediaTools(string ytDlp, bool deleteArchives)
    {
        SetYtDlpPath(ytDlp);
        settings.DeleteArchivesAfterExtraction = deleteArchives;
        scheduler.DeleteArchivesAfterExtraction = deleteArchives;
    }

    private void SetYtDlpPath(string path)
    {
        settings.YtDlpPath = path;
        engine.MediaExtractor.ConfiguredPath = path;
    }

    internal string FindTool(MediaTool tool) => ToolManagerService.Shared.FindExecutable(tool,
        tool == MediaTool.YtDlp ? settings.YtDlpPath : tool == MediaTool.Ffmpeg ? settings.FfmpegPath : null);

    internal void SetYtDlpCookies(YtDlpBrowserCookies option) =>
        engine.MediaExtractor.BrowserCookies = settings.YtDlpCookies = option;

    internal async Task<string> InstallToolAsync(MediaTool tool, IProgress<double> progress, CancellationToken token)
    {
        var path = tool == MediaTool.YtDlp
            ? await ToolManagerService.Shared.UpdateYtDlpAsync(progress, token)
            : await ToolManagerService.Shared.InstallAsync(tool, progress, token);
        if (tool == MediaTool.YtDlp) SetYtDlpPath(path);
        else if (tool == MediaTool.Ffmpeg) SetFfmpegPath(path);
        return path;
    }

    internal async Task UseExistingAsync(DownloadState job, string? takeoverId = null)
    {
        var current = await GetDownloadAsync(job.Id) ?? throw new IOException("The existing download is no longer available.");
        if (current.Status == DownloadStatus.Completed)
        {
            ValidateCompletedFile(current);
            using var open = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(current.Path) { UseShellExecute = true });
        }
        else if (current.Status is DownloadStatus.Paused or DownloadStatus.Queued or DownloadStatus.Failed)
            await scheduler.ResumeAsync(current.Id);
        else if (current.Status is not (DownloadStatus.Downloading or DownloadStatus.Merging or DownloadStatus.Finalizing))
            throw new IOException("The existing download cannot be opened or resumed in its current state.");
        if (takeoverId is not null && !await engine.UseExistingForTakeoverAsync(takeoverId, current.Id))
            throw new IOException("The browser request expired.");
    }

    public async Task AddAsync(DownloadRequest request, bool start)
    {
        await engine.AddAsync(request with { Queue = (request.Queue ?? new()) with { Held = !start } });
        if (start) await scheduler.NotifyAdmissionAsync();
    }

    public Task<TakeoverRequest?> GetTakeoverStatusAsync(string id, CancellationToken token = default) =>
        engine.GetTakeoverStatusAsync(id, token);

    public Task<TakeoverRequest> RecordTakeoverAsync(string id, DateTimeOffset expires, bool reject = false) =>
        engine.RecordTakeoverAsync(id, expires, reject);

    internal async Task<DownloadState?> GetDownloadAsync(Guid id) =>
        (await engine.LoadAsync()).FirstOrDefault(job => job.State.Id == id)?.State;

    internal async Task<bool> ReplaceDownloadSourceAsync(Guid id, string url, DownloadHeaders? headers = null,
        bool confirm = false, string? takeoverId = null)
    {
        if (!await engine.ReplaceDownloadSourceAsync(id, url, headers, confirm, resume: false, takeoverId))
            return false;
        await scheduler.ResumeAsync(id, bypass: true);
        return true;
    }

    internal void ValidateCompletedFile(DownloadState state) => engine.ValidateCompletedFile(state);

    public async Task<TakeoverRequest?> AcceptTakeoverAsync(string id, DownloadRequest request, bool start)
    {
        var (takeover, created) = await engine.AcceptTakeoverAsync(id,
            request with { Queue = (request.Queue ?? new()) with { Held = !start } });
        if (start && created) await scheduler.NotifyAdmissionAsync();
        return takeover;
    }

    public Task DeleteAsync(DownloadRow row) => RunAsync(async () =>
    {
        if (!await engine.DeleteAsync(row.Id)) return;
        rows.Remove(row.Id);
        VisibleDownloads.Remove(row);
        OnPropertyChanged(nameof(IsEmpty));
        UpdateCommands();
    });

    public async Task ShutdownAsync()
    {
        await scheduler.StopAsync();
        await engine.PauseAllAsync();
    }
    public Task CloseAdmissionsAsync() => engine.CloseAdmissionsAsync();

    public void ApplySettings(string directory, long limit, Microsoft.UI.Xaml.ElementTheme theme,
        bool allowUnc, bool allowReparsePoints)
    {
        var policy = new SafePathValidator(allowUnc, allowReparsePoints);
        policy.DirectoryPath(directory);
        engine.SetPathPolicy(policy);
        settings.AllowUncPaths = allowUnc;
        settings.AllowDirectoryReparsePoints = allowReparsePoints;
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

