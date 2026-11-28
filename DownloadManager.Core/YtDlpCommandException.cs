using System.Text.RegularExpressions;
using CliWrap;

namespace DownloadManager.Core;

public enum YtDlpBrowserCookies { None, Edge, Chrome, Brave, Firefox }

public sealed class YtDlpCommandException : IOException
{
    public int ExitCode { get; }
    public string TechnicalDetails { get; }
    public bool NeedsRuntime { get; }
    public bool AuthenticationChallenge { get; }

    internal YtDlpCommandException(string executable, IReadOnlyList<string> arguments, int exitCode, string stderr)
        : this(executable, arguments, exitCode, Prepare(executable, exitCode, stderr)) { }

    private static (string Text, string Message) Prepare(string executable, int exitCode, string stderr)
    {
        var text = Clean(stderr);
        return (text, MessageFor(executable, exitCode, text));
    }

    private YtDlpCommandException(string executable, IReadOnlyList<string> arguments, int exitCode,
        (string Text, string Message) diagnostic)
        : base(diagnostic.Message)
    {
        var stderr = diagnostic.Text;
        ExitCode = exitCode;
        NeedsRuntime = IsRuntimeFailure(stderr);
        AuthenticationChallenge = IsChallenge(stderr);
        var display = arguments.ToArray();
        for (var i = 0; i < display.Length; i++)
        {
            if (i > 0 && display[i - 1] == "--cookies") display[i] = "<temporary cookie file>";
            else display[i] = Clean(display[i]);
        }
        var command = Cli.Wrap(executable).WithArguments(display);
        TechnicalDetails = $"\"{executable}\" {command.Arguments}\nExit code: {exitCode}\n\nstderr:\n" +
            (string.IsNullOrWhiteSpace(stderr) ? "(no diagnostic output)" : stderr.TrimEnd());
    }

    private YtDlpCommandException(YtDlpCommandException failed, YtDlpCommandException first)
        : base(failed.Message, failed)
    {
        ExitCode = failed.ExitCode;
        NeedsRuntime = failed.NeedsRuntime;
        AuthenticationChallenge = failed.AuthenticationChallenge;
        TechnicalDetails = first.TechnicalDetails + "\n\nBrowser-cookie retry:\n" + failed.TechnicalDetails;
    }

    internal YtDlpCommandException WithPrevious(YtDlpCommandException first) => new(this, first);

    private static string MessageFor(string executable, int code, string stderr)
    {
        var errors = stderr.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
            .Select(line => line[6..].Trim()).Distinct().ToArray();
        var message = errors.Length > 0 ? string.Join(" ", errors.Take(4)) :
            stderr.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault(line => !line.StartsWith("WARNING:", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(message))
            return IsRuntimeFailure(stderr)
                ? "YouTube needs a supported JavaScript runtime. Install or update Deno in Tools / Dependencies."
                : $"{Path.GetFileName(executable)} exited with code {code}.";
        return message.Length > 1200 ? message[..1200] + "…" : message;
    }

    private static bool IsRuntimeFailure(string text) =>
        text.Contains("no supported JavaScript runtime", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("no supported JS runtime", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("no JavaScript runtime", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("no JS runtime", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("unsupported JS runtime", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("JS runtime is not supported", StringComparison.OrdinalIgnoreCase);

    private static bool IsChallenge(string text) => Regex.IsMatch(text,
        @"sign in to confirm|not a bot|HTTP(?: Error)?\s+(?:403|429)\b|too many requests|bot check",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string Clean(string value)
    {
        var plain = Regex.Replace(value, @"\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)|\x1B\[[0-?]*[ -/]*[@-~]", "");
        plain = Regex.Replace(plain, @"(?i)\b(Cookie|Authorization|Set-Cookie)\s*:[^\r\n]*", "$1: [redacted]");
        plain = Regex.Replace(plain, @"https?://[^\s""'<>\]]+", match =>
        {
            var url = Regex.Replace(match.Value, @"(?i)(https?://)[^/\s@]+@", "$1[redacted]@");
            var delimiter = url.IndexOfAny(['?', '#']);
            return delimiter < 0 ? url : url[..delimiter] + "?[redacted]";
        }, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return new string(plain.Where(ch => !char.IsControl(ch) || ch is '\r' or '\n' or '\t').ToArray());
    }
}
