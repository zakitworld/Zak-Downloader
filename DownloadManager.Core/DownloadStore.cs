using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace DownloadManager.Core;

internal sealed class DownloadStore : IAsyncDisposable
{
    internal static string Redact(string value) => Regex.Replace(value,
        @"[?&]([^=?&#\s'""<>]+)=[^&#\s'""<>]*", match =>
            Uri.UnescapeDataString(match.Groups[1].Value).ToLowerInvariant() is
                "token" or "sig" or "signature" or "x-amz-signature" or "authorization" or "x-amz-security-token"
                ? match.Value[..(match.Groups[1].Length + 2)] + "[redacted]" : match.Value,
        RegexOptions.CultureInvariant);
    private const int SchemaVersion = 3;
    private const int Capacity = 64;
    private readonly string connectionString;
    private readonly Channel<Action> critical = Channel.CreateBounded<Action>(
        new BoundedChannelOptions(Capacity) { SingleReader = true });
    private readonly Channel<bool> wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite
    });
    private readonly Dictionary<Guid, DownloadState> periodic = [];
    private readonly Task writer;

    public DownloadStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 5 }.ToString();
        writer = Task.Run(WriteLoopAsync);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private SqliteConnection OpenWriter()
    {
        var connection = Open();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA synchronous=FULL";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public Task<DownloadState[]> LoadAsync() => WriteAsync(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        var version = Convert.ToInt32(command.ExecuteScalar());
        if (version > SchemaVersion)
            throw new InvalidDataException("The downloads database was created by a newer version of Zak Downloader.");
        if (version < SchemaVersion)
        {
            command.CommandText = "PRAGMA journal_mode=WAL";
            command.ExecuteScalar();
            using var migration = connection.BeginTransaction();
            command.Transaction = migration;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS downloads (id TEXT PRIMARY KEY, state TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS takeovers (
                    request_id TEXT PRIMARY KEY, status INTEGER NOT NULL, download_id TEXT,
                    created_utc INTEGER NOT NULL, expires_utc INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS corrupt_downloads (
                    id TEXT PRIMARY KEY, state TEXT NOT NULL, reason TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS scheduler_state (
                    id INTEGER PRIMARY KEY CHECK(id=1), state TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS source_credentials (
                    id TEXT PRIMARY KEY, protected_headers BLOB NOT NULL
                );
                PRAGMA user_version=3;
                """;
            command.ExecuteNonQuery();
            migration.Commit();
            command.Transaction = null;
        }
        command.CommandText = "SELECT id, state FROM downloads";
        var downloads = new List<DownloadState>();
        var corrupt = new List<(string Id, string State, string Reason)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var id = reader.GetString(0);
                var json = reader.GetString(1);
                try
                {
                    var state = JsonSerializer.Deserialize<DownloadState>(json);
                    if (state is null || !Guid.TryParse(id, out var key) || key == Guid.Empty || state.Id != key ||
                        state.Url is null || string.IsNullOrWhiteSpace(state.Path) || state.Segments is null ||
                        state.Segments.Any(segment => segment is null) ||
                        state.Adaptive is { Completed: null } || !Enum.IsDefined(state.Status) ||
                        state.SegmentCount is < 1 or > 32 || state.BytesPerSecond < 0)
                        throw new JsonException("Invalid download state.");
                    downloads.Add(state);
                }
                catch (JsonException ex)
                {
                    corrupt.Add((id, json, ex.Message));
                    Trace.TraceWarning("Quarantining invalid download row {0}.", id);
                }
            }
        }
        foreach (var row in corrupt)
        {
            using var quarantine = connection.BeginTransaction();
            command.Transaction = quarantine;
            command.CommandText = """
                INSERT OR REPLACE INTO corrupt_downloads (id, state, reason) VALUES ($id, $state, $reason);
                DELETE FROM source_credentials WHERE id=$id;
                DELETE FROM downloads WHERE id=$id;
                """;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$id", row.Id);
            command.Parameters.AddWithValue("$state", row.State);
            command.Parameters.AddWithValue("$reason", row.Reason);
            command.ExecuteNonQuery();
            quarantine.Commit();
        }
        return downloads.ToArray();
    });

    public Task SaveAsync(DownloadState state) => WriteAsync(connection =>
    {
        DropCheckpoint(state.Id);
        if (state.Status is DownloadStatus.Completed or DownloadStatus.LinkExpired)
        {
            using var transaction = connection.BeginTransaction();
            Save(connection, state, transaction);
            SetSourceHeaders(connection, transaction, state.Id, null);
            if (state.Status == DownloadStatus.Completed && state.Overwrite is { } original)
            {
                using var supersede = connection.CreateCommand();
                supersede.Transaction = transaction;
                supersede.CommandText = """
                    UPDATE downloads SET state=json_set(state, '$.Status', $superseded)
                    WHERE id=$id AND json_extract(state, '$.Status')=$completed
                    """;
                supersede.Parameters.AddWithValue("$id", original.DownloadId.ToString());
                supersede.Parameters.AddWithValue("$completed", (int)DownloadStatus.Completed);
                supersede.Parameters.AddWithValue("$superseded", (int)DownloadStatus.Superseded);
                supersede.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        else Save(connection, state);
        return true;
    });

    public void QueueCheckpoint(DownloadState state)
    {
        lock (periodic)
        {
            if (periodic.Count >= Capacity && !periodic.ContainsKey(state.Id)) return;
            periodic[state.Id] = state;
        }
        wake.Writer.TryWrite(true);
    }

    public Task DeleteAsync(Guid id) => WriteAsync(connection =>
    {
        DropCheckpoint(id);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM downloads WHERE id=$id; DELETE FROM source_credentials WHERE id=$id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        var removed = command.ExecuteNonQuery();
        transaction.Commit();
        return removed;
    });

    public SchedulerSnapshot LoadScheduler()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT state FROM scheduler_state WHERE id=1";
        return command.ExecuteScalar() is string json
            ? JsonSerializer.Deserialize<SchedulerSnapshot>(json) ?? new() : new();
    }

    public Task SaveSchedulerAsync(SchedulerSnapshot state) => WriteAsync(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO scheduler_state (id, state) VALUES (1, $state)
            ON CONFLICT(id) DO UPDATE SET state=excluded.state
            """;
        command.Parameters.AddWithValue("$state", JsonSerializer.Serialize(state));
        return command.ExecuteNonQuery();
    });

    private void DropCheckpoint(Guid id)
    {
        lock (periodic) periodic.Remove(id);
    }

    private static void Save(SqliteConnection connection, DownloadState state, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO downloads (id, state) VALUES ($id, $state)
            ON CONFLICT(id) DO UPDATE SET state=excluded.state
            """;
        command.Parameters.AddWithValue("$id", state.Id.ToString());
        command.Parameters.AddWithValue("$state", JsonSerializer.Serialize(state with
        {
            Error = state.Error is null ? null : Redact(state.Error)
        }));
        command.ExecuteNonQuery();
    }

    public Dictionary<Guid, DownloadHeaders> LoadSourceHeaders()
    {
        var headers = new Dictionary<Guid, DownloadHeaders>();
        if (!OperatingSystem.IsWindows()) return headers;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, protected_headers FROM source_credentials";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (!Guid.TryParse(reader.GetString(0), out var id) || reader.GetValue(1) is not byte[] encrypted) continue;
            try
            {
                var plain = ProtectedData.Unprotect(encrypted, id.ToByteArray(), DataProtectionScope.CurrentUser);
                try
                {
                    if (JsonSerializer.Deserialize<DownloadHeaders>(plain) is { } restored) headers[id] = restored;
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException)
            {
                Trace.TraceWarning("Could not restore protected download credentials for {0}.", id);
            }
        }
        return headers;
    }

    public Task<bool> ReplaceSourceAsync(DownloadState state, DownloadHeaders? headers, string? takeoverId) =>
        WriteAsync(connection =>
        {
            byte[]? encrypted = null;
            if (headers is not null)
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Protected source credentials require Windows.");
                var plain = JsonSerializer.SerializeToUtf8Bytes<DownloadHeaders>(headers);
                try { encrypted = ProtectedData.Protect(plain, state.Id.ToByteArray(), DataProtectionScope.CurrentUser); }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            DropCheckpoint(state.Id);
            using var transaction = connection.BeginTransaction();
            if (takeoverId is not null && !AcceptPendingTakeover(connection, transaction, takeoverId, state.Id))
                return false;
            Save(connection, state, transaction);
            SetSourceHeaders(connection, transaction, state.Id, encrypted);
            transaction.Commit();
            return true;
        });

    private static void SetSourceHeaders(SqliteConnection connection, SqliteTransaction transaction, Guid id, byte[]? encrypted)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = encrypted is null ? "DELETE FROM source_credentials WHERE id=$id" : """
            INSERT INTO source_credentials (id, protected_headers) VALUES ($id, $headers)
            ON CONFLICT(id) DO UPDATE SET protected_headers=excluded.protected_headers
            """;
        command.Parameters.AddWithValue("$id", id.ToString());
        if (encrypted is not null) command.Parameters.AddWithValue("$headers", encrypted);
        command.ExecuteNonQuery();
    }

    public TakeoverRequest? GetTakeover(string requestId)
    {
        using var connection = Open();
        return GetTakeover(connection, requestId);
    }

    private static TakeoverRequest? GetTakeover(SqliteConnection connection, string requestId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT status, download_id, created_utc, expires_utc FROM takeovers WHERE request_id=$id
            """;
        command.Parameters.AddWithValue("$id", requestId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var expires = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3));
        var status = (TakeoverStatus)reader.GetInt32(0);
        if (status == TakeoverStatus.PendingProposal && expires <= DateTimeOffset.UtcNow)
            status = TakeoverStatus.Rejected;
        return new(requestId, status, reader.IsDBNull(1) ? null : Guid.Parse(reader.GetString(1)),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)), expires);
    }

    public Task<TakeoverRequest> RecordTakeoverAsync(string requestId, DateTimeOffset expires, bool reject) =>
        WriteAsync(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO takeovers (request_id, status, created_utc, expires_utc)
            VALUES ($id, $status, $now, $expires)
            ON CONFLICT(request_id) DO UPDATE SET status=$status WHERE $reject=1 AND status=$pending
            """;
        command.Parameters.AddWithValue("$id", requestId);
        command.Parameters.AddWithValue("$status", reject ? (int)TakeoverStatus.Rejected : (int)TakeoverStatus.PendingProposal);
        command.Parameters.AddWithValue("$pending", (int)TakeoverStatus.PendingProposal);
        command.Parameters.AddWithValue("$reject", reject ? 1 : 0);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$expires", expires.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
        return GetTakeover(connection, requestId)!;
    });

    public Task<bool> AcceptTakeoverAsync(string requestId, DownloadState state) => WriteAsync(connection =>
    {
        using var transaction = connection.BeginTransaction();
        if (!AcceptPendingTakeover(connection, transaction, requestId, state.Id)) return false;
        Save(connection, state, transaction);
        transaction.Commit();
        return true;
    });

    private static bool AcceptPendingTakeover(SqliteConnection connection, SqliteTransaction transaction, string requestId, Guid id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE takeovers SET status=$accepted, download_id=$download
            WHERE request_id=$id AND status=$pending AND expires_utc > $now
            """;
        command.Parameters.AddWithValue("$id", requestId);
        command.Parameters.AddWithValue("$accepted", (int)TakeoverStatus.Accepted);
        command.Parameters.AddWithValue("$pending", (int)TakeoverStatus.PendingProposal);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$download", id.ToString());
        return command.ExecuteNonQuery() == 1;
    }

    public Task<bool> AttachTakeoverAsync(string requestId, Guid id) => WriteAsync(connection =>
    {
        using var transaction = connection.BeginTransaction();
        if (!AcceptPendingTakeover(connection, transaction, requestId, id)) return false;
        transaction.Commit();
        return true;
    });

    private async Task<T> WriteAsync<T>(Func<SqliteConnection, T> write)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        await critical.Writer.WriteAsync(() =>
        {
            try
            {
                using var connection = OpenWriter();
                result.SetResult(write(connection));
            }
            catch (Exception ex) { result.SetException(ex); }
        }).ConfigureAwait(false);
        wake.Writer.TryWrite(true);
        return await result.Task.ConfigureAwait(false);
    }

    private async Task WriteLoopAsync()
    {
        while (await wake.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            wake.Reader.TryRead(out _);
            Drain();
        }
        Drain();
    }

    private void Drain()
    {
        while (true)
        {
            while (critical.Reader.TryRead(out var write)) write();
            DownloadState checkpoint;
            lock (periodic)
            {
                if (periodic.Count == 0) return;
                var next = periodic.First();
                checkpoint = next.Value;
                periodic.Remove(next.Key);
            }
            try
            {
                using var connection = OpenWriter();
                Save(connection, checkpoint);
            }
            catch (Exception ex) { Trace.TraceWarning("Periodic checkpoint failed for {0}: {1}", checkpoint.Id, Redact(ex.Message)); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        critical.Writer.TryComplete();
        wake.Writer.TryComplete();
        await writer.ConfigureAwait(false);
    }
}

