using System.IO;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Text.Json;
using DocuPack.Core.Models;
using DocuPack.Core.Services;
using DocuPack.Core.Storage;
using Microsoft.Data.Sqlite;

namespace DocuPack.Engine.Storage;

public sealed class SqlitePackVectorStore
{
    private readonly string _connectionString;

    public SqlitePackVectorStore(string databasePath)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();

        InitializeDatabase();
    }

    private void InitializeDatabase()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = PackDatabaseSchema.InitializeSchemaSql;
        command.ExecuteNonQuery();
    }

    public async Task<IReadOnlyDictionary<string, IndexedDocumentRecord>> GetIndexedDocumentsAsync(CancellationToken ct = default)
    {
        var records = new Dictionary<string, IndexedDocumentRecord>(StringComparer.OrdinalIgnoreCase);

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT file_name, file_path, file_extension, sha256_hash, file_size_bytes, 
                   last_modified_utc, chunk_count, indexed_at_utc 
            FROM indexed_documents;
        """;

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var fileName = reader.GetString(0);
            records[fileName] = new IndexedDocumentRecord(
                FileName: fileName,
                FilePath: reader.GetString(1),
                FileExtension: reader.GetString(2),
                Sha256Hash: reader.GetString(3),
                FileSizeBytes: reader.GetInt64(4),
                LastModifiedUtc: DateTime.Parse(reader.GetString(5)),
                ChunkCount: reader.GetInt32(6),
                IndexedAtUtc: DateTime.Parse(reader.GetString(7))
            );
        }

        return records;
    }

    /// <summary>
    /// Removes a document from the tracking registry and deletes all corresponding
    /// vector embeddings and FTS5 search index records from SQLite.
    /// </summary>
    public async Task DeleteDocumentChunksAsync(string fileName, CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        // Pattern matches the naming scheme produced during chunking: "{docTitle}_loc{N}_c{N}"
        string filePrefix = $"{Path.GetFileNameWithoutExtension(fileName)}_";

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            -- 1. Remove file tracking row
            DELETE FROM indexed_documents WHERE file_name = @fileName;

            -- 2. Remove all chunk vectors
            DELETE FROM vector_records WHERE id LIKE @prefix || '%';

            -- 3. Remove all chunk entries from FTS5 index
            DELETE FROM vector_records_fts WHERE id LIKE @prefix || '%';
        """;
        cmd.Parameters.AddWithValue("@fileName", fileName);
        cmd.Parameters.AddWithValue("@prefix", filePrefix);

        await cmd.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Cleans up unallocated SQLite database pages and reclaims disk space
    /// following document deletions.
    /// </summary>
    public async Task ReclaimDiskSpaceAsync(CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA incremental_vacuum;";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task UpsertChunksBatchAsync(
        IReadOnlyList<(ExtractedChunk Chunk, ReadOnlyMemory<float> Embedding)> items,
        CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        foreach (var (chunk, embedding) in items)
        {
            ct.ThrowIfCancellationRequested();

            byte[] vectorBytes = MemoryMarshal.AsBytes(embedding.Span).ToArray();

            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                INSERT OR REPLACE INTO vector_records (id, text, vector, metadata_json, created_at_utc)
                VALUES (@id, @text, @vector, @metadata, @createdAt);

                INSERT INTO vector_records_fts (id, text) VALUES (@id, @text);
            """;

            cmd.Parameters.AddWithValue("@id", chunk.Id);
            cmd.Parameters.AddWithValue("@text", chunk.Text);
            cmd.Parameters.AddWithValue("@vector", vectorBytes);
            cmd.Parameters.AddWithValue("@metadata", chunk.MetadataJson);
            cmd.Parameters.AddWithValue("@createdAt", DateTime.UtcNow.ToString("O"));

            await cmd.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    public async Task RecordIndexedDocumentAsync(IndexedDocumentRecord record, CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO indexed_documents (
                file_name, file_path, file_extension, sha256_hash, file_size_bytes, 
                last_modified_utc, chunk_count, indexed_at_utc
            ) VALUES (
                @fileName, @filePath, @ext, @hash, @size, @modified, @chunkCount, @indexedAt
            );
        """;

        cmd.Parameters.AddWithValue("@fileName", record.FileName);
        cmd.Parameters.AddWithValue("@filePath", record.FilePath);
        cmd.Parameters.AddWithValue("@ext", record.FileExtension);
        cmd.Parameters.AddWithValue("@hash", record.Sha256Hash);
        cmd.Parameters.AddWithValue("@size", record.FileSizeBytes);
        cmd.Parameters.AddWithValue("@modified", record.LastModifiedUtc.ToString("O"));
        cmd.Parameters.AddWithValue("@chunkCount", record.ChunkCount);
        cmd.Parameters.AddWithValue("@indexedAt", record.IndexedAtUtc.ToString("O"));

        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<SearchResult>> HybridSearchAsync(
        ReadOnlyMemory<float> queryVector,
        string queryText,
        int topK = 4,
        float minRelevance = 0.35f,
        bool useHybrid = true,
        CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);

        var vectorScores = new Dictionary<string, (float Score, string Text, string Meta)>();

        // 1. Vector Search using SIMD Cosine Similarity
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT id, text, vector, metadata_json FROM vector_records;";
            await using var reader = await cmd.ExecuteReaderAsync(ct);

            while (await reader.ReadAsync(ct))
            {
                string id = reader.GetString(0);
                string text = reader.GetString(1);
                byte[] rawBytes = (byte[])reader[2];
                string metaJson = reader.IsDBNull(3) ? "{}" : reader.GetString(3);

                var storedVector = MemoryMarshal.Cast<byte, float>(rawBytes);
                float similarity = TensorPrimitives.CosineSimilarity(queryVector.Span, storedVector);

                if (similarity >= minRelevance)
                {
                    vectorScores[id] = (similarity, text, metaJson);
                }
            }
        }

        if (!useHybrid)
        {
            return vectorScores
                .OrderByDescending(x => x.Value.Score)
                .Take(topK)
                .Select(x => new SearchResult(
                    x.Key,
                    x.Value.Text,
                    x.Value.Score,
                    JsonSerializer.Deserialize<Dictionary<string, object?>>(x.Value.Meta) ?? new()))
                .ToList();
        }

        // 2. FTS5 BM25 Keyword Search
        var ftsRanks = new Dictionary<string, int>();
        try
        {
            await using var ftsCmd = connection.CreateCommand();
            string sanitized = queryText.Replace("\"", "").Replace("'", "").Trim();
            ftsCmd.CommandText = """
                SELECT id, rank 
                FROM vector_records_fts 
                WHERE vector_records_fts MATCH @query 
                ORDER BY rank 
                LIMIT 50;
            """;
            ftsCmd.Parameters.AddWithValue("@query", sanitized);

            await using var ftsReader = await ftsCmd.ExecuteReaderAsync(ct);
            int rankOrder = 1;
            while (await ftsReader.ReadAsync(ct))
            {
                ftsRanks[ftsReader.GetString(0)] = rankOrder++;
            }
        }
        catch
        {
            // If FTS fails or query contains invalid match syntax, proceed with vector scores
        }

        // 3. Reciprocal Rank Fusion (RRF)
        const float k = 60f;
        var rrfScores = new Dictionary<string, float>();

        var sortedVectorKeys = vectorScores
            .OrderByDescending(x => x.Value.Score)
            .Select(x => x.Key)
            .ToList();

        for (int i = 0; i < sortedVectorKeys.Count; i++)
        {
            string id = sortedVectorKeys[i];
            rrfScores[id] = 1.0f / (k + (i + 1));
        }

        foreach (var (id, ftsRank) in ftsRanks)
        {
            float ftsScore = 1.0f / (k + ftsRank);
            if (rrfScores.ContainsKey(id))
            {
                rrfScores[id] += ftsScore;
            }
            else if (vectorScores.ContainsKey(id))
            {
                rrfScores[id] = ftsScore;
            }
        }

        return rrfScores
            .OrderByDescending(x => x.Value)
            .Take(topK)
            .Where(x => vectorScores.ContainsKey(x.Key))
            .Select(x =>
            {
                var item = vectorScores[x.Key];
                return new SearchResult(
                    x.Key,
                    item.Text,
                    item.Score,
                    JsonSerializer.Deserialize<Dictionary<string, object?>>(item.Meta) ?? new()
                );
            })
            .ToList();
    }

    /// <summary>
    /// Flushes all pending WAL frames into the main database file.
    /// Crucial before creating .docupack zip exports.
    /// </summary>
    public async Task CheckpointWalAsync(CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<string?> GetMetadataAsync(string key, CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS pack_metadata (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            SELECT value FROM pack_metadata WHERE key = @key;
        """;
        cmd.Parameters.AddWithValue("@key", key);

        var result = await cmd.ExecuteScalarAsync(ct);
        return result?.ToString();
    }

    public async Task SetMetadataAsync(string key, string value, CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS pack_metadata (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            INSERT OR REPLACE INTO pack_metadata (key, value) VALUES (@key, @value);
        """;
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@value", value);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Retrieves grounded chunks scoped strictly to a specific document filename.
    /// </summary>
    public async Task<IReadOnlyList<SearchResult>> SearchByDocumentFileAsync(
        string targetFileName,
        ReadOnlyMemory<float> queryVector,
        int topK = 6,
        CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);

        string cleanFileName = Path.GetFileName(targetFileName);
        string filePrefix = $"{Path.GetFileNameWithoutExtension(cleanFileName)}_";

        var matches = new List<SearchResult>();

        await using var cmd = connection.CreateCommand();
        // Match chunk id prefix or metadata_json file attribute
        cmd.CommandText = """
            SELECT id, text, vector, metadata_json 
            FROM vector_records 
            WHERE id LIKE @prefix || '%' 
               OR metadata_json LIKE '%' || @fileName || '%';
        """;
        cmd.Parameters.AddWithValue("@prefix", filePrefix);
        cmd.Parameters.AddWithValue("@fileName", cleanFileName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            string id = reader.GetString(0);
            string text = reader.GetString(1);
            byte[] rawBytes = (byte[])reader[2];
            string metaJson = reader.IsDBNull(3) ? "{}" : reader.GetString(3);

            var storedVector = MemoryMarshal.Cast<byte, float>(rawBytes);
            float similarity = TensorPrimitives.CosineSimilarity(queryVector.Span, storedVector);

            var meta = JsonSerializer.Deserialize<Dictionary<string, object?>>(metaJson) ?? new();
            matches.Add(new SearchResult(id, text, similarity, meta));
        }

        return matches
            .OrderByDescending(x => x.Similarity)
            .Take(topK)
            .ToList();
    }
}