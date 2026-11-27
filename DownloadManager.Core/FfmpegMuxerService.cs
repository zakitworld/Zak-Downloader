using System.Globalization;
using CliWrap;

namespace DownloadManager.Core;

internal sealed class FfmpegMuxerService
{
    public string? ConfiguredPath { get; set; }

    public string FindExecutable()
    {
        if (!string.IsNullOrWhiteSpace(ConfiguredPath))
        {
            var path = Path.GetFullPath(ConfiguredPath.Trim().Trim('"'));
            if (File.Exists(path)) return path;
            throw new FileNotFoundException("The configured FFmpeg executable could not be found.");
        }

        var bundled = Path.Combine(AppContext.BaseDirectory, "Assets", "Tools", "ffmpeg.exe");
        if (File.Exists(bundled)) return bundled;
        var name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(directory.Trim('"'))) continue;
            var path = Path.Combine(directory.Trim('"'), name);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("FFmpeg was not found. Set its executable path in Settings or install it on PATH.");
    }

    public async Task RemuxAsync(string executable, string primary, string? audio, string output,
        double duration, Action<double> report, CancellationToken token)
    {
        var arguments = new List<string>
        {
            "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-progress", "pipe:2",
            "-protocol_whitelist", "file", "-f", Format(primary), "-i", primary
        };
        if (audio is not null)
            arguments.AddRange(["-protocol_whitelist", "file", "-f", Format(audio), "-i", audio,
                "-map", "0:v:0", "-map", "1:a:0"]);
        else
            arguments.AddRange(["-map", "0:v:0?", "-map", "0:a:0?"]);
        // The MP4 muxer automatically applies aac_adtstoasc for ADTS AAC.
        arguments.AddRange(["-c", "copy", "-movflags", "+faststart", "-f", "mp4", output]);
        await RunAsync(executable, arguments, line =>
        {
            const string prefix = "out_time_us=";
            if (duration > 0 && line.StartsWith(prefix, StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(prefix.Length), CultureInfo.InvariantCulture, out var time))
                report(Math.Clamp(time / 1_000_000d / duration * 100, 0, 99));
        }, token).ConfigureAwait(false);

        if (!File.Exists(output) || new FileInfo(output).Length < 32)
            throw new IOException("FFmpeg did not produce a valid MP4 file.");
        await RunAsync(executable, ["-nostdin", "-hide_banner", "-loglevel", "error", "-xerror",
            "-protocol_whitelist", "file", "-f", "mov", "-i", output, "-map", "0:v:0?", "-map", "0:a:0?", "-c", "copy",
            "-f", "null", "-"], null, token).ConfigureAwait(false);
        using var handle = File.OpenHandle(output, FileMode.Open, FileAccess.Write);
        RandomAccess.FlushToDisk(handle);
    }

    private static string Format(string path) => Path.GetExtension(path) switch
    {
        ".ts" => "mpegts",
        ".aac" => "aac",
        _ => "mov"
    };

    private static async Task RunAsync(string executable, IEnumerable<string> arguments, Action<string>? report,
        CancellationToken token)
    {
        var errors = new Queue<string>();
        var result = await Cli.Wrap(executable).WithArguments(arguments)
            .WithValidation(CommandResultValidation.None)
            .WithStandardErrorPipe(PipeTarget.ToDelegate(line =>
            {
                report?.Invoke(line);
                if (!line.Contains('='))
                {
                    if (errors.Count == 6) errors.Dequeue();
                    errors.Enqueue(line[..Math.Min(line.Length, 500)]);
                }
            }))
            .ExecuteAsync(token).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new IOException($"FFmpeg exited with code {result.ExitCode}. {string.Join(" ", errors)}");
    }
}

