namespace DocuPack.Core.Models;

/// <summary>
/// Represents a row in the SQLite 'indexed_documents' table used for incremental change tracking.
/// </summary>
public sealed record IndexedDocumentRecord(
    string FilePath,
    string FileName,
    string FileExtension,
    string Sha256Hash,
    long FileSizeBytes,
    DateTime LastModifiedUtc,
    int ChunkCount,
    DateTime IndexedAtUtc
);