using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DownloadManager.Core;

internal sealed class DownloadStore
{
    private readonly string connectionString;

    public DownloadStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    public DownloadState[] Load()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS downloads (id TEXT PRIMARY KEY, state TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
        command.CommandText = "SELECT state FROM downloads";
        using var reader = command.ExecuteReader();
        var downloads = new List<DownloadState>();
        while (reader.Read())
            downloads.Add(JsonSerializer.Deserialize<DownloadState>(reader.GetString(0))!);
        return downloads.ToArray();
    }

    public void Save(DownloadState state) => Execute("""
        INSERT INTO downloads (id, state) VALUES ($id, $state)
        ON CONFLICT(id) DO UPDATE SET state=excluded.state
        """, state.Id, JsonSerializer.Serialize(state));

    public void Delete(Guid id) => Execute("DELETE FROM downloads WHERE id=$id", id, null);

    private void Execute(string sql, Guid id, string? state)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id.ToString());
        if (state is not null)
            command.Parameters.AddWithValue("$state", state);
        command.ExecuteNonQuery();
    }
}

