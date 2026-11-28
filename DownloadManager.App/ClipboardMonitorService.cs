using DownloadManager.Core;
using Microsoft.UI.Dispatching;
using Windows.ApplicationModel.DataTransfer;

namespace DownloadManager.App;

internal sealed class ClipboardMonitorService(DispatcherQueue dispatcher, Action<Uri> suggest) : IDisposable
{
    private ClipboardUrlFilter filter = new();
    private bool enabled;
    private int revision;

    public void SetEnabled(bool value)
    {
        if (enabled == value) return;
        enabled = value;
        if (enabled) Clipboard.ContentChanged += OnChanged;
        else
        {
            Clipboard.ContentChanged -= OnChanged;
            filter = new();
        }
    }

    private void OnChanged(object? sender, object args) => dispatcher.TryEnqueue(async () =>
    {
        if (!enabled) return;
        var current = ++revision;
        try
        {
            var content = Clipboard.GetContent();
            if (!content.Contains(StandardDataFormats.Text)) return;
            var text = await content.GetTextAsync();
            if (enabled && current == revision && filter.Accept(text) is { } uri) suggest(uri);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { }
    });

    public void Dispose()
    {
        revision++;
        SetEnabled(false);
    }
}
