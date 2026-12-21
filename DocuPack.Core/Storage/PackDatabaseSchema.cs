namespace DocuPack.Core.Storage;

public static class PackDatabaseSchema
{
    public const string InitializeSchemaSql = """
        -- High-throughput settings for bulk writes
        PRAGMA journal_mode = WAL;
        PRAGMA synchronous = NORMAL;

        -- 1. Metadata tracking for incremental sync
        CREATE TABLE IF NOT EXISTS indexed_documents (
            file_name TEXT PRIMARY KEY,
            file_path TEXT NOT NULL,
            file_extension TEXT NOT NULL,
            sha256_hash TEXT NOT NULL,
            file_size_bytes INTEGER NOT NULL,
            last_modified_utc TEXT NOT NULL,
            chunk_count INTEGER NOT NULL,
            indexed_at_utc TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_indexed_docs_hash ON indexed_documents(sha256_hash);

        -- 2. Dense vector records (embeddings stored as binary float arrays)
        CREATE TABLE IF NOT EXISTS vector_records (
            id TEXT PRIMARY KEY,
            text TEXT NOT NULL,
            vector BLOB NOT NULL,
            metadata_json TEXT,
            created_at_utc TEXT NOT NULL
        );

        -- 3. Full-Text Search (BM25) table for hybrid search
        CREATE VIRTUAL TABLE IF NOT EXISTS vector_records_fts USING fts5(
            id UNINDEXED,
            text
        );
    """;
}