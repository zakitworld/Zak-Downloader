using DownloadManager.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace DownloadManager.App;

public sealed partial class MainWindow
{
    private async void BatchClicked(object sender, RoutedEventArgs args)
    {
        if (closing || dialogOpen) return;
        try
        {
            var (configuration, _) = await model.Scheduler.GetSettingsAsync();
            if (closing || dialogOpen) return;
            await ShowDialogAsync(new BatchImportDialog(model, WindowNative.GetWindowHandle(this), configuration)
            {
                XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme
            });
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private sealed record MediaChoice(string Label, MediaSelection Selection);

    private static MediaChoice[] MediaChoices(MediaMetadata metadata)
    {
        static bool HasCodec(string? codec) => codec is not null and not "none";
        static string Size(long? bytes) => bytes is { } known ? $" • ~{known / 1048576d:0.#} MiB" : "";
        var audioSize = metadata.Formats.LastOrDefault(format => !HasCodec(format.VideoCodec) && HasCodec(format.AudioCodec))?.Bytes;
        MediaChoice Choice(string label, string selector, MediaOutput output, long? size = null) =>
            new(label + Size(size), new(selector, output, metadata.Title, size));
        var best = metadata.Formats.LastOrDefault(format => HasCodec(format.VideoCodec));
        var presets = new List<MediaChoice>
        {
            Choice("Best Video + Audio (MP4)", "bv*+ba/b", MediaOutput.Mp4, best?.Bytes is { } bytes
                ? bytes + (HasCodec(best.AudioCodec) ? 0 : audioSize ?? 0) : null)
        };
        foreach (var format in metadata.Formats.Where(format => HasCodec(format.VideoCodec) &&
            format.Id.Length <= 80 && format.Id.All(ch => char.IsAsciiLetterOrDigit(ch) || "_.-".Contains(ch)))
            .OrderByDescending(format => format.Height).ThenByDescending(format => format.Fps))
        {
            var hasAudio = HasCodec(format.AudioCodec);
            var label = $"{format.Resolution}{(format.Fps is > 0 ? $" · {format.Fps:0.#} fps" : "")} MP4 · {format.VideoCodec}";
            presets.Add(Choice(label, format.Id + (hasAudio ? "" : "+bestaudio"), MediaOutput.Mp4,
                format.Bytes is { } size ? size + (hasAudio ? 0 : audioSize ?? 0) : null));
        }
        presets.Add(Choice("Audio Only (M4A)", "bestaudio/best", MediaOutput.M4a, audioSize));
        presets.Add(Choice("Audio Only (MP3)", "bestaudio/best", MediaOutput.Mp3, audioSize));
        return presets.ToArray();
    }

    private StackPanel ToolField(TextBox field, params Button[] actions)
    {
        var browse = new Button { Content = "Browse…" };
        browse.Click += async (_, _) =>
        {
            try
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add(".exe");
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
                if (await picker.PickSingleFileAsync() is { } file) field.Text = file.Path;
            }
            catch (Exception ex) { ShowError(ex.Message); }
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { browse } };
        foreach (var action in actions) buttons.Children.Add(action);
        return new StackPanel { Spacing = 4, Children = { field, buttons } };
    }
}
