using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using DownloadManager.Core;

using var input = Console.OpenStandardInput();
using var output = Console.OpenStandardOutput();
while (true)
{
    BrowserMessage? message;
    try { message = await BrowserProtocol.ReadAsync<BrowserMessage>(input, CancellationToken.None); }
    catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
    {
        var malformed = Failure(IpcDiagnostic.Malformed, "Invalid native message.");
        Console.Error.WriteLine(malformed.DiagnosticCode);
        await BrowserProtocol.WriteAsync(output, malformed, CancellationToken.None);
        break;
    }
    if (message is null)
        break;

    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
    BrowserReply reply;
    try
    {
        if (message.Action is not ("download" or "ping" or "takeoverStatus" or "rejectTakeover"))
            reply = Failure(IpcDiagnostic.Malformed, "Unsupported native request.");
        else
            reply = await ExchangeAsync(message, deadline.Token);
    }
    catch (UnauthorizedAccessException)
    {
        reply = Failure(IpcDiagnostic.AccessDenied, "The desktop pipe denied this user or elevation level.");
    }
    catch (Exception ex) when (ex is InvalidDataException or JsonException or EndOfStreamException)
    {
        reply = Failure(IpcDiagnostic.Malformed, "The desktop bridge returned invalid data.");
    }
    catch (Exception)
    {
        reply = Failure(IpcDiagnostic.Unavailable, "Zak Downloader did not confirm the request.");
    }

    if (reply.DiagnosticCode is { } code) Console.Error.WriteLine(code);
    await BrowserProtocol.WriteAsync(output, reply, CancellationToken.None);
}

static async Task<BrowserReply> ExchangeAsync(BrowserMessage message, CancellationToken token)
{
    var elapsed = Stopwatch.StartNew();
    var sawPipe = false;
    var launched = false;
    // Reserve enough of the overall deadline for the desktop's 15-second request window.
    while (elapsed.Elapsed < TimeSpan.FromSeconds(23))
    {
        token.ThrowIfCancellationRequested();
        var availability = PipeProbe.GetAvailability();
        if (availability == IpcDiagnostic.AccessDenied)
            return Failure(IpcDiagnostic.AccessDenied, "The desktop pipe denied access.");
        if (availability != IpcDiagnostic.Unavailable)
        {
            sawPipe = true;
            using var pipe = new NamedPipeClientStream(".", BrowserProtocol.PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.ConnectAsync(200, token); }
            catch (TimeoutException) { continue; }
            await BrowserProtocol.WriteAsync(pipe, message, token);
            return await BrowserProtocol.ReadAsync<BrowserReply>(pipe, token)
                ?? Failure(IpcDiagnostic.Unavailable, "The app closed the connection before confirming the request.");
        }
        if (!sawPipe && !launched && elapsed.Elapsed >= TimeSpan.FromSeconds(1))
        {
            if (message.Action != "download") break;
            LaunchDesktop();
            launched = true;
        }
        await Task.Delay(100, token);
    }
    return sawPipe
        ? Failure(IpcDiagnostic.Busy, "Zak Downloader is busy. Try the request again.")
        : Failure(IpcDiagnostic.Unavailable, "Zak Downloader is unavailable.");
}

static BrowserReply Failure(IpcDiagnostic code, string message) => new(false, message, DiagnosticCode: code.ToString());

static void LaunchDesktop()
{
    var appId = File.ReadAllText(Path.Combine(BrowserProtocol.RegistrationFolder, "app-id.txt")).Trim();
    if (appId.StartsWith("exe:", StringComparison.Ordinal))
    {
        var executable = appId[4..];
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable) ||
            !Path.GetFileName(executable).Equals("DownloadManager.App.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The registered Zak Downloader executable could not be found.");
        using var desktop = Process.Start(new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!
        });
        return;
    }
    if (!Regex.IsMatch(appId, @"^[a-zA-Z0-9._-]+![a-zA-Z0-9._-]+$"))
        throw new InvalidDataException("Invalid application ID.");
    using var process = Process.Start(new ProcessStartInfo
    {
        FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
        ArgumentList = { @"shell:AppsFolder\" + appId }
    });
}

internal static class PipeProbe
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WaitNamedPipeW(string name, uint timeout);

    public static IpcDiagnostic? GetAvailability()
    {
        if (WaitNamedPipeW(@"\\.\pipe\" + BrowserProtocol.PipeName, 1)) return null;
        return Marshal.GetLastWin32Error() switch
        {
            5 => IpcDiagnostic.AccessDenied,     // ERROR_ACCESS_DENIED
            121 or 231 => IpcDiagnostic.Busy,    // ERROR_SEM_TIMEOUT or ERROR_PIPE_BUSY
            2 or 3 => IpcDiagnostic.Unavailable, // ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND
            var error => throw new IOException($"Could not inspect the desktop pipe (Win32 {error}).")
        };
    }
}

