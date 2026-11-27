using System.Diagnostics;
using System.IO.Pipes;
using System.Text.RegularExpressions;
using DownloadManager.Core;

using var input = Console.OpenStandardInput();
using var output = Console.OpenStandardOutput();
while (true)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    BrowserMessage? message;
    try { message = await BrowserProtocol.ReadAsync<BrowserMessage>(input, deadline.Token); }
    catch (Exception)
    {
        await BrowserProtocol.WriteAsync(output, new BrowserReply(false, "Invalid native message."), CancellationToken.None);
        break;
    }
    if (message is null)
        break;

    BrowserReply reply;
    try
    {
        using var pipe = new NamedPipeClientStream(".", BrowserProtocol.PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(250, deadline.Token); }
        catch (TimeoutException) when (message.Action == "download")
        {
            var appId = File.ReadAllText(Path.Combine(BrowserProtocol.RegistrationFolder, "app-id.txt")).Trim();
            if (!Regex.IsMatch(appId, @"^[a-zA-Z0-9._-]+![a-zA-Z0-9._-]+$"))
                throw new InvalidDataException("Invalid application ID.");
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                ArgumentList = { @"shell:AppsFolder\" + appId }
            });
            await pipe.ConnectAsync(18_000, deadline.Token);
        }
        await BrowserProtocol.WriteAsync(pipe, message, deadline.Token);
        reply = await BrowserProtocol.ReadAsync<BrowserReply>(pipe, deadline.Token)
            ?? new BrowserReply(false, "The app closed the connection.");
    }
    catch (Exception)
    {
        reply = new BrowserReply(false, "Zak Downloader is unavailable. Check browser integration in Settings.");
    }

    await BrowserProtocol.WriteAsync(output, reply, CancellationToken.None);
}

