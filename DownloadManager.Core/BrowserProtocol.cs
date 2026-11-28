using System.Buffers.Binary;
using System.Text.Json;

namespace DownloadManager.Core;

public sealed record BrowserMessage(string Action, string? Url = null, string? FileName = null,
    string? Referer = null, string? UserAgent = null, string? Cookies = null, string? Authorization = null, string? Origin = null,
    bool Adaptive = false, string? RequestId = null, bool IsAutomaticTakeover = false, DateTimeOffset? ExpiresUtc = null,
    long? TotalBytes = null, bool MediaPage = false);

public sealed record BrowserReply(bool Ok, string? Error = null, string? Status = null, Guid? DownloadId = null,
    string? DiagnosticCode = null);

public enum IpcDiagnostic { Busy, AccessDenied, Unavailable, Malformed }

public enum TakeoverStatus { PendingProposal, Accepted, Rejected }

public sealed record TakeoverRequest(string RequestId, TakeoverStatus Status, Guid? DownloadId,
    DateTimeOffset CreatedUtc, DateTimeOffset ExpiresUtc);

public static class BrowserProtocol
{
    public const string PipeName = "WinUIDownloadManagerPipe";
    public const string HostName = "com.custom.downloadmanager";
    public const int MaxSize = 128 * 1024;
    public static string RegistrationFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinUIDownloadManager");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<T?> ReadAsync<T>(Stream stream, CancellationToken token) where T : class
    {
        var prefix = new byte[4];
        if (await stream.ReadAsync(prefix.AsMemory(0, 1), token).ConfigureAwait(false) == 0)
            return null;
        await stream.ReadExactlyAsync(prefix.AsMemory(1), token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
        if (length is 0 or > MaxSize)
            throw new InvalidDataException("Invalid message length.");

        var data = new byte[length];
        await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(data, Json) ?? throw new InvalidDataException("Empty message.");
    }

    public static async Task WriteAsync<T>(Stream stream, T message, CancellationToken token)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        if (data.Length > MaxSize)
            throw new InvalidDataException("Message is too large.");
        var prefix = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix, (uint)data.Length);
        await stream.WriteAsync(prefix, token).ConfigureAwait(false);
        await stream.WriteAsync(data, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }
}

