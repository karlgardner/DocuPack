using DocuPack.Core.Extractors;
using DocuPack.Core.Models;
using DocuPack.Core.Storage;
using DocuPack.Core.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DocuPack.Core.Services;

public sealed class KnowledgePackSyncService
{
    private readonly IEnumerable<IDocumentExtractor> _extractors;

    public KnowledgePackSyncService(IEnumerable<IDocumentExtractor> extractors)
    {
        _extractors = extractors;
    }

    /// <summary>
    /// Scans the pack's docs folder, identifies new/changed/deleted files,
    /// purges removed documents from SQLite, extracts text chunks, and delegates chunk insertion to the callback.
    /// </summary>
    public async Task<SyncReport> SyncPackAsync(
        string packRootDirectory,
        Func<Task<IReadOnlyDictionary<string, IndexedDocumentRecord>>> getExistingRecordsAsync,
        Func<string, Task> deleteDocumentChunksAsync,
        Func<IReadOnlyList<ExtractedChunk>, Task> persistChunksAsync,
        Func<IndexedDocumentRecord, Task> recordIndexedDocumentAsync,
        Func<Task>? reclaimSpaceAsync = null,
        IProgress<SyncProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var startTime = DateTime.UtcNow;
        var report = new SyncReport();

        var docsDirectory = Path.Combine(packRootDirectory, "docs");
        if (!Directory.Exists(docsDirectory))
        {
            Directory.CreateDirectory(docsDirectory);
        }

        // 1. Gather all documents currently on disk
        var filesOnDisk = Directory.GetFiles(docsDirectory, "*.*", SearchOption.AllDirectories);
        var diskFileNames = filesOnDisk.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 2. Fetch existing tracked documents from database
        var existingRecords = await getExistingRecordsAsync();

        // 3. Purge orphaned records (deleted from disk, but still in database)
        foreach (var (fileName, _) in existingRecords)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!diskFileNames.Contains(fileName))
            {
                await deleteDocumentChunksAsync(fileName);
                report.DeletedCount++;
                progress?.Report(new SyncProgress(0, filesOnDisk.Length, fileName, "Deleted from library (Pruned from Vector DB)"));
            }
        }

        // 4. Ingest new or modified documents
        int currentIndex = 0;
        foreach (var filePath in filesOnDisk)
        {
            cancellationToken.ThrowIfCancellationRequested();
            currentIndex++;

            string fileName = Path.GetFileName(filePath);
            string extension = Path.GetExtension(filePath).ToLowerInvariant();

            var extractor = _extractors.FirstOrDefault(e => e.CanHandle(extension));
            if (extractor is null)
            {
                // Skip unsupported extensions
                continue;
            }

            var fileInfo = new FileInfo(filePath);
            string fileHash = await ComputeSha256Async(filePath, cancellationToken);

            // Check if file is already indexed and unchanged
            if (existingRecords.TryGetValue(fileName, out var existing))
            {
                if (existing.Sha256Hash.Equals(fileHash, StringComparison.OrdinalIgnoreCase) &&
                    existing.FileSizeBytes == fileInfo.Length)
                {
                    report.SkippedCount++;
                    progress?.Report(new SyncProgress(currentIndex, filesOnDisk.Length, fileName, "Skipped (Up to date)"));
                    continue;
                }

                // File was modified: remove old chunks before re-indexing
                await deleteDocumentChunksAsync(fileName);
                report.UpdatedCount++;
            }
            else
            {
                report.AddedCount++;
            }

            // Extract sections using the matched extractor
            progress?.Report(new SyncProgress(currentIndex, filesOnDisk.Length, fileName, "Extracting and Chunking"));

            var chunksToStore = new List<ExtractedChunk>();
            int chunkIndex = 0;

            await foreach (var section in extractor.ExtractSectionsAsync(filePath, cancellationToken))
            {
                var subChunks = TextChunker.SplitByCharacters(section.Text, chunkSize: 400, overlap: 80);

                foreach (var text in subChunks)
                {
                    string chunkId = $"{Path.GetFileNameWithoutExtension(fileName)}_loc{section.LocationIndex}_c{chunkIndex++}";

                    var metadata = new Dictionary<string, object?>
                    {
                        ["title"] = section.DocumentTitle,
                        ["file"] = fileName,
                        ["ext"] = extension,
                        ["locationIndex"] = section.LocationIndex,
                        ["locationLabel"] = section.LocationLabel
                    };

                    chunksToStore.Add(new ExtractedChunk(
                        Id: chunkId,
                        Text: text,
                        MetadataJson: JsonSerializer.Serialize(metadata)
                    ));
                }
            }

            // Persist chunks (embedding generation happens in Engine via the delegate)
            if (chunksToStore.Count > 0)
            {
                await persistChunksAsync(chunksToStore);
            }

            // Record document in tracker
            var record = new IndexedDocumentRecord(
                FilePath: filePath,
                FileName: fileName,
                FileExtension: extension,
                Sha256Hash: fileHash,
                FileSizeBytes: fileInfo.Length,
                LastModifiedUtc: fileInfo.LastWriteTimeUtc,
                ChunkCount: chunksToStore.Count,
                IndexedAtUtc: DateTime.UtcNow
            );

            await recordIndexedDocumentAsync(record);
        }

        // 5. Reclaim disk space if any books were removed
        if (report.DeletedCount > 0 && reclaimSpaceAsync != null)
        {
            await reclaimSpaceAsync();
        }

        report.Elapsed = DateTime.UtcNow - startTime;
        return report;
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var stream = File.OpenRead(filePath);
        using var sha = SHA256.Create();
        byte[] hash = await sha.ComputeHashAsync(stream, ct);
        return Convert.ToHexString(hash);
    }

    /// <summary>
    /// Computes a fast folder fingerprint using file names, lengths, and modification dates.
    /// Takes ~1-2ms even for 600+ files.
    /// </summary>
    public static string ComputeLibraryFingerprint(string packRootDirectory)
    {
        var docsDirectory = Path.Combine(packRootDirectory, "docs");
        if (!Directory.Exists(docsDirectory)) return string.Empty;

        var dirInfo = new DirectoryInfo(docsDirectory);
        var files = dirInfo.EnumerateFiles("*.*", SearchOption.AllDirectories)
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        foreach (var file in files)
        {
            sb.Append($"{file.Name}|{file.Length}|{file.LastWriteTimeUtc.Ticks};");
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }
}

public sealed record ExtractedChunk(
    string Id,
    string Text,
    string MetadataJson
);