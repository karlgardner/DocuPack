using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DocuPack.Core.Models;
using Microsoft.Data.Sqlite;

namespace DocuPack.Engine.Storage;

public sealed class SqliteConversationStore
{
    private readonly string _connectionString;

    public SqliteConversationStore(string databasePath)
    {
        string? dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        InitializeDatabase();
    }

    private void InitializeDatabase()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;

            CREATE TABLE IF NOT EXISTS sessions (
                id TEXT PRIMARY KEY,
                pack_id TEXT NOT NULL,
                title TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS messages (
                id TEXT PRIMARY KEY,
                session_id TEXT NOT NULL,
                role TEXT NOT NULL,
                content TEXT NOT NULL,
                citations_json TEXT NULL,
                created_at TEXT NOT NULL,
                FOREIGN KEY (session_id) REFERENCES sessions(id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_sessions_pack ON sessions(pack_id, updated_at DESC);
            CREATE INDEX IF NOT EXISTS idx_messages_session ON messages(session_id, created_at ASC);
        """;
        cmd.ExecuteNonQuery();
    }

    public async Task<List<ConversationSession>> GetSessionsAsync(string packId, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, pack_id, title, created_at, updated_at
            FROM sessions
            WHERE pack_id = @pack_id
            ORDER BY updated_at DESC;
        """;
        cmd.Parameters.AddWithValue("@pack_id", packId);

        var list = new List<ConversationSession>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new ConversationSession(
                Id: reader.GetString(0),
                PackId: reader.GetString(1),
                Title: reader.GetString(2),
                CreatedAtUtc: DateTime.Parse(reader.GetString(3)),
                UpdatedAtUtc: DateTime.Parse(reader.GetString(4))
            ));
        }

        return list;
    }

    public async Task CreateSessionAsync(ConversationSession session, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO sessions (id, pack_id, title, created_at, updated_at)
            VALUES (@id, @pack_id, @title, @created_at, @updated_at);
        """;
        cmd.Parameters.AddWithValue("@id", session.Id);
        cmd.Parameters.AddWithValue("@pack_id", session.PackId);
        cmd.Parameters.AddWithValue("@title", session.Title);
        cmd.Parameters.AddWithValue("@created_at", session.CreatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("@updated_at", session.UpdatedAtUtc.ToString("O"));

        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task UpdateSessionTitleAsync(string sessionId, string title, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE sessions 
            SET title = @title, updated_at = @updated_at 
            WHERE id = @id;
        """;
        cmd.Parameters.AddWithValue("@id", sessionId);
        cmd.Parameters.AddWithValue("@title", title);
        cmd.Parameters.AddWithValue("@updated_at", DateTime.UtcNow.ToString("O"));

        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task TouchSessionAsync(string sessionId, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE sessions SET updated_at = @updated_at WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", sessionId);
        cmd.Parameters.AddWithValue("@updated_at", DateTime.UtcNow.ToString("O"));

        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteSessionAsync(string sessionId, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM messages WHERE session_id = @id;
            DELETE FROM sessions WHERE id = @id;
        """;
        cmd.Parameters.AddWithValue("@id", sessionId);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<ConversationMessage>> GetMessagesAsync(string sessionId, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, session_id, role, content, citations_json, created_at
            FROM messages
            WHERE session_id = @session_id
            ORDER BY created_at ASC;
        """;
        cmd.Parameters.AddWithValue("@session_id", sessionId);

        var list = new List<ConversationMessage>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new ConversationMessage(
                Id: reader.GetString(0),
                SessionId: reader.GetString(1),
                Role: reader.GetString(2),
                Content: reader.GetString(3),
                CitationsJson: reader.IsDBNull(4) ? null : reader.GetString(4),
                CreatedAtUtc: DateTime.Parse(reader.GetString(5))
            ));
        }

        return list;
    }

    public async Task AppendMessageAsync(ConversationMessage message, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO messages (id, session_id, role, content, citations_json, created_at)
            VALUES (@id, @session_id, @role, @content, @citations_json, @created_at);
        """;
        cmd.Parameters.AddWithValue("@id", message.Id);
        cmd.Parameters.AddWithValue("@session_id", message.SessionId);
        cmd.Parameters.AddWithValue("@role", message.Role);
        cmd.Parameters.AddWithValue("@content", message.Content);
        cmd.Parameters.AddWithValue("@citations_json", (object?)message.CitationsJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@created_at", message.CreatedAtUtc.ToString("O"));

        await cmd.ExecuteNonQueryAsync(ct);
        await TouchSessionAsync(message.SessionId, ct);
    }
}