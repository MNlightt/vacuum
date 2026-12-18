using Vacuum.Core;
using Microsoft.Data.Sqlite;

namespace Vacuum.Cli;

/// <summary>Content hashes in a local SQLite file, so "unchanged since last run" survives restarts.</summary>
public sealed class SqliteVersionStore : IVersionStore, IDisposable
{
    private readonly SqliteConnection _db;

    public SqliteVersionStore(string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _db = new SqliteConnection($"Data Source={path}");
        _db.Open();
        Execute("""
            CREATE TABLE IF NOT EXISTS doc_version (
                doc_id     TEXT PRIMARY KEY,
                hash       TEXT NOT NULL,
                updated_at TEXT NOT NULL
            )
            """);
    }

    public string? GetHash(string docId)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT hash FROM doc_version WHERE doc_id = $id";
        cmd.Parameters.AddWithValue("$id", docId);
        return cmd.ExecuteScalar() as string;
    }

    public void SetHash(string docId, string hash) => Execute("""
        INSERT INTO doc_version (doc_id, hash, updated_at) VALUES ($id, $hash, $now)
        ON CONFLICT(doc_id) DO UPDATE SET hash = excluded.hash, updated_at = excluded.updated_at
        """, ("$id", docId), ("$hash", hash), ("$now", DateTimeOffset.Now.ToString("O")));

    public void Dispose() => _db.Dispose();

    private void Execute(string sql, params (string Name, object Value)[] args)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }
}
