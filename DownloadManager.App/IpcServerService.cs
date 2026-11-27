using System.IO.Pipes;
using DownloadManager.Core;

namespace DownloadManager.App;

internal sealed class IpcServerService : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private Task? listener;

    public void Start(Func<BrowserMessage, CancellationToken, Task<BrowserReply>> receive)
    {
        listener ??= Task.Run(() => ListenAsync(receive, stop.Token));
    }

    private static async Task ListenAsync(Func<BrowserMessage, CancellationToken, Task<BrowserReply>> receive,
        CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(BrowserProtocol.PipeName, PipeDirection.InOut,
                    1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token);
                using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
                request.CancelAfter(TimeSpan.FromSeconds(15));
                BrowserReply response;
                try
                {
                    var message = await BrowserProtocol.ReadAsync<BrowserMessage>(pipe, request.Token);
                    response = message switch
                    {
                        { Action: "ping" } => new BrowserReply(true),
                        { Action: "download" } => await receive(message, request.Token),
                        _ => new BrowserReply(false, "Unsupported request.")
                    };
                }
                catch (Exception) when (!request.IsCancellationRequested)
                {
                    response = new BrowserReply(false, "The app could not accept the request.");
                }
                await BrowserProtocol.WriteAsync(pipe, response, request.Token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception)
            {
                try { await Task.Delay(150, token); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        stop.Dispose();
    }
}

