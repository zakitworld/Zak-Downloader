using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using DownloadManager.Core;

namespace DownloadManager.App;

internal sealed class IpcServerService : IAsyncDisposable
{
    private const int MaxClients = 4;
    private readonly CancellationTokenSource stopAccepting = new();
    private readonly object lifecycle = new();
    private Task? listener;
    private Task? stopping;

    public void Start(Func<BrowserMessage, CancellationToken, Task<BrowserReply>> receive)
    {
        lock (lifecycle)
        {
            if (listener is not null || stopping is not null) return;
            var token = stopAccepting.Token;
            listener = Task.WhenAll(Enumerable.Range(0, MaxClients)
                .Select(_ => Task.Run(() => ListenAsync(receive, token))));
        }
    }

    private static async Task ListenAsync(Func<BrowserMessage, CancellationToken, Task<BrowserReply>> receive,
        CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(BrowserProtocol.PipeName, PipeDirection.InOut,
                    MaxClients, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token);
                using var request = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                BrowserReply response;
                try
                {
                    var message = await BrowserProtocol.ReadAsync<BrowserMessage>(pipe, request.Token);
                    response = message switch
                    {
                        { Action: "ping" } => new BrowserReply(true),
                        { Action: "download" or "takeoverStatus" or "rejectTakeover" } => await receive(message, request.Token),
                        _ => new BrowserReply(false, "Unsupported request.", DiagnosticCode: nameof(IpcDiagnostic.Malformed))
                    };
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException or EndOfStreamException)
                {
                    response = new BrowserReply(false, "Invalid request.", DiagnosticCode: nameof(IpcDiagnostic.Malformed));
                }
                catch (Exception ex) when (!request.IsCancellationRequested)
                {
                    Trace.TraceWarning("Pipe request failed: {0}", ex.GetType().Name);
                    response = new BrowserReply(false, "The app could not accept the request.",
                        DiagnosticCode: nameof(IpcDiagnostic.Unavailable));
                }
                await BrowserProtocol.WriteAsync(pipe, response, request.Token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Trace.TraceWarning("Pipe listener failed: {0}", ex.GetType().Name);
                try { await Task.Delay(150, token); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    public Task StopAsync()
    {
        lock (lifecycle) return stopping ??= DrainAsync(listener);
    }

    private async Task DrainAsync(Task? pending)
    {
        try
        {
            await stopAccepting.CancelAsync().ConfigureAwait(false);
            if (pending is not null) await pending.ConfigureAwait(false);
        }
        finally { stopAccepting.Dispose(); }
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}

