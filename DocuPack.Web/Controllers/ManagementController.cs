using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DocuPack.Core.Extractors;
using DocuPack.Core.Models;
using DocuPack.Core.Services;
using DocuPack.Core.Text;
using DocuPack.Engine.Embeddings;
using DocuPack.Engine.Management;
using DocuPack.Engine.Storage;
using DocuPack.Web.Models;
using Microsoft.AspNetCore.Mvc;

namespace DocuPack.Web.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ManagementController : ControllerBase
{
    private const long MaxLibrarySizeBytes = 5L * 1024 * 1024 * 1024; // 5 GB
    private static readonly ConcurrentDictionary<string, ExportJobStatus> _exportJobs = new();

    private readonly KnowledgePackManager _packManager;
    private readonly IEnumerable<IDocumentExtractor> _extractors;
    private readonly OnnxEmbeddingGenerator _embedder;
    private readonly IWebHostEnvironment _env;

    public ManagementController(
        KnowledgePackManager packManager,
        IEnumerable<IDocumentExtractor> extractors,
        OnnxEmbeddingGenerator embedder,
        IWebHostEnvironment env)
    {
        _packManager = packManager;
        _extractors = extractors;
        _embedder = embedder;
        _env = env;
    }

    public sealed class ExportJobStatus
    {
        public string JobId { get; init; } = "";
        public string PackId { get; init; } = "";
        public string State { get; set; } = "running"; // running | ready | failed
        public int ProcessedFiles { get; set; }
        public int TotalFiles { get; set; }
        public int Percent { get; set; }
        public string CurrentFile { get; set; } = "";
        public string? TempZipPath { get; set; }
        public string? Error { get; set; }
    }

    private static long GetDirectorySizeBytes(string directoryPath)
    {
        if (!Directory.Exists(directoryPath)) return 0;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; } catch { }
        }
        return total;
    }

    private sealed class DeleteOnDisposeFileStream : FileStream
    {
        private readonly string _path;

        public DeleteOnDisposeFileStream(string path)
            : base(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true)
        {
            _path = path;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                try { if (System.IO.File.Exists(_path)) System.IO.File.Delete(_path); } catch { }
            }
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            try { if (System.IO.File.Exists(_path)) System.IO.File.Delete(_path); } catch { }
        }
    }

    [HttpGet("{packId}/documents")]
    public async Task<ActionResult<IReadOnlyList<DocumentItemSummary>>> GetDocuments(string packId)
    {
        var pack = _packManager.GetPack(packId);
        if (pack is null)
            return NotFound($"Pack '{packId}' not found.");

        var docs = await pack.VectorStore.GetIndexedDocumentsAsync();

        var list = docs.Values.Select(d => new DocumentItemSummary(
            FileName: d.FileName,
            FileExtension: d.FileExtension,
            FileSizeBytes: d.FileSizeBytes,
            ChunkCount: d.ChunkCount,
            IndexedAtUtc: d.IndexedAtUtc,
            ViewUrl: $"/api/documents/{pack.Manifest.Id}/{Uri.EscapeDataString(d.FileName)}"
        )).OrderBy(d => d.FileName).ToList();

        return Ok(list);
    }

    [HttpPost("{packId}/upload")]
    [RequestSizeLimit(250_000_000)] // 250 MB max per file
    public async Task<ActionResult<PackOperationResult>> UploadDocument(string packId, IFormFile file, CancellationToken ct)
    {
        var pack = _packManager.GetPack(packId);
        if (pack is null)
            return NotFound(new PackOperationResult(false, $"Pack '{packId}' not found."));

        if (file is null || file.Length == 0)
            return BadRequest(new PackOperationResult(false, "No file uploaded."));

        string fileName = Path.GetFileName(file.FileName);
        string ext = Path.GetExtension(fileName).ToLowerInvariant();

        var extractor = _extractors.FirstOrDefault(e => e.CanHandle(ext));
        if (extractor is null)
            return BadRequest(new PackOperationResult(false, $"Unsupported format '{ext}'. Only .pdf, .docx, .doc, and .txt are supported."));

        string destinationPath = Path.Combine(pack.DocsDirectory, fileName);

        // Enforce 5 GB library threshold before saving
        long currentLibraryBytes = GetDirectorySizeBytes(pack.PackDirectory);
        long existingFileBytes = System.IO.File.Exists(destinationPath) ? new FileInfo(destinationPath).Length : 0;
        long projectedBytes = currentLibraryBytes - existingFileBytes + file.Length;

        if (projectedBytes > MaxLibrarySizeBytes)
        {
            double projectedGb = projectedBytes / (1024d * 1024 * 1024);
            return BadRequest(new PackOperationResult(
                false,
                $"Upload rejected: adding '{fileName}' would bring this library to {projectedGb:N2} GB, exceeding the 5.00 GB limit."));
        }

        // 1. Save raw file to disk
        await using (var stream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write))
        {
            await file.CopyToAsync(stream, ct);
        }

        // 2. Compute SHA-256
        string fileHash;
        await using (var stream = System.IO.File.OpenRead(destinationPath))
        {
            using var sha = SHA256.Create();
            byte[] hash = await sha.ComputeHashAsync(stream, ct);
            fileHash = Convert.ToHexString(hash);
        }

        // 3. Purge existing chunks if updating an existing document
        await pack.VectorStore.DeleteDocumentChunksAsync(fileName, ct);

        // 4. Extract and chunk text
        var chunksToStore = new List<ExtractedChunk>();
        int chunkIndex = 0;

        await foreach (var section in extractor.ExtractSectionsAsync(destinationPath, ct))
        {
            var subChunks = TextChunker.SplitByCharacters(section.Text, chunkSize: 400, overlap: 80);
            foreach (var text in subChunks)
            {
                string chunkId = $"{Path.GetFileNameWithoutExtension(fileName)}_loc{section.LocationIndex}_c{chunkIndex++}";
                var metadata = new Dictionary<string, object?>
                {
                    ["title"] = section.DocumentTitle,
                    ["file"] = fileName,
                    ["ext"] = ext,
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

        // 5. Generate embeddings and persist chunks
        if (chunksToStore.Count > 0)
        {
            var texts = chunksToStore.Select(c => c.Text).ToList();
            var embeddings = await _embedder.GenerateAsync(texts, cancellationToken: ct);

            var batch = chunksToStore
                .Zip(embeddings, (c, e) => (c, e.Vector))
                .ToList();

            await pack.VectorStore.UpsertChunksBatchAsync(batch, ct);
        }

        // 6. Record metadata in tracking table
        var record = new IndexedDocumentRecord(
            FilePath: destinationPath,
            FileName: fileName,
            FileExtension: ext,
            Sha256Hash: fileHash,
            FileSizeBytes: file.Length,
            LastModifiedUtc: DateTime.UtcNow,
            ChunkCount: chunksToStore.Count,
            IndexedAtUtc: DateTime.UtcNow
        );

        await pack.VectorStore.RecordIndexedDocumentAsync(record, ct);

        // 7. Update the fast library fingerprint so future startups bypass syncing
        string newFingerprint = KnowledgePackSyncService.ComputeLibraryFingerprint(pack.PackDirectory);
        await pack.VectorStore.SetMetadataAsync("library_fingerprint", newFingerprint, ct);

        return Ok(new PackOperationResult(true, $"Successfully indexed '{fileName}' ({chunksToStore.Count} chunks)."));
    }

    [HttpDelete("{packId}/docs/{fileName}")]
    public async Task<ActionResult<PackOperationResult>> DeleteDocument(string packId, string fileName, CancellationToken ct)
    {
        var pack = _packManager.GetPack(packId);
        if (pack is null)
            return NotFound(new PackOperationResult(false, $"Pack '{packId}' not found."));

        string safeName = Path.GetFileName(fileName);
        string filePath = Path.Combine(pack.DocsDirectory, safeName);

        // 1. Delete physical file if present
        if (System.IO.File.Exists(filePath))
        {
            System.IO.File.Delete(filePath);
        }

        // 2. Remove tracking row, chunk vectors, and FTS5 entries
        await pack.VectorStore.DeleteDocumentChunksAsync(safeName, ct);

        // 3. Reclaim SQLite space
        await pack.VectorStore.ReclaimDiskSpaceAsync(ct);

        // 4. Update the fast library fingerprint so future startups bypass syncing
        string newFingerprint = KnowledgePackSyncService.ComputeLibraryFingerprint(pack.PackDirectory);
        await pack.VectorStore.SetMetadataAsync("library_fingerprint", newFingerprint, ct);

        return Ok(new PackOperationResult(true, $"Document '{safeName}' purged from library."));
    }

    [HttpPost("packs/create")]
    public ActionResult<PackOperationResult> CreatePack([FromBody] CreatePackRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(new PackOperationResult(false, "Invalid pack configuration."));

        string slug = request.Id.Trim().ToLowerInvariant();
        string librariesRoot = Path.Combine(_env.ContentRootPath, "Libraries");
        string newPackDir = Path.Combine(librariesRoot, slug);

        if (Directory.Exists(newPackDir))
            return Conflict(new PackOperationResult(false, $"A library with ID '{slug}' already exists."));

        // 1. Create directory structure
        Directory.CreateDirectory(newPackDir);
        Directory.CreateDirectory(Path.Combine(newPackDir, "docs"));

        // 2. Create pack.json
        var queries = request.SampleQueriesCsv?
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList() ?? [];

        var manifest = new PackManifest
        {
            Id = slug,
            DisplayName = request.DisplayName.Trim(),
            Description = request.Description.Trim(),
            SystemPrompt = request.SystemPrompt.Trim(),
            SampleQueries = queries,
            RagSettings = new PackRagSettings
            {
                TopK = 4,
                MinRelevance = 0.30f,
                UseHybrid = true
            }
        };

        string json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
        System.IO.File.WriteAllText(Path.Combine(newPackDir, "pack.json"), json);

        // 3. Hot-mount the pack into memory (using app.key if available)
        string appKeyPath = Path.Combine(_env.ContentRootPath, "app.key");
        string? appKeyToken = System.IO.File.Exists(appKeyPath) ? System.IO.File.ReadAllText(appKeyPath).Trim() : null;

        _packManager.MountPackDirectory(newPackDir, appKeyToken);

        return Ok(new PackOperationResult(true, $"Knowledge Pack '{manifest.DisplayName}' created successfully.", slug));
    }

    [HttpPost("{packId}/export/start")]
    public ActionResult StartExport(string packId)
    {
        var pack = _packManager.GetPack(packId);
        if (pack is null)
            return NotFound(new { error = $"Pack '{packId}' not found." });

        long packSize = GetDirectorySizeBytes(pack.PackDirectory);
        if (packSize > MaxLibrarySizeBytes)
        {
            double gb = packSize / (1024d * 1024 * 1024);
            return BadRequest(new { error = $"Library is {gb:N2} GB, which exceeds the 5.00 GB export limit." });
        }

        string jobId = Guid.NewGuid().ToString("N");
        var job = new ExportJobStatus
        {
            JobId = jobId,
            PackId = packId,
            State = "running",
            Percent = 0,
            CurrentFile = "Preparing..."
        };
        _exportJobs[jobId] = job;

        string appTempRoot = Path.Combine(_env.ContentRootPath, ".temp");
        Directory.CreateDirectory(appTempRoot);
        string tempZipPath = Path.Combine(appTempRoot, $"{packId}_{jobId}.docupack");
        job.TempZipPath = tempZipPath;

        _ = Task.Run(async () =>
        {
            try
            {
                // 1. Flush SQLite WAL frames into the primary .db file
                await pack.VectorStore.CheckpointWalAsync(CancellationToken.None);

                var packDir = new DirectoryInfo(pack.PackDirectory);
                var allFiles = packDir.GetFiles("*", SearchOption.AllDirectories)
                    .Where(f => !f.Extension.Equals(".db-wal", StringComparison.OrdinalIgnoreCase) &&
                                !f.Extension.Equals(".db-shm", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                job.TotalFiles = allFiles.Count;

                await using (var zipStream = new FileStream(tempZipPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true))
                using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: false))
                {
                    for (int i = 0; i < allFiles.Count; i++)
                    {
                        var file = allFiles[i];
                        job.CurrentFile = file.Name;

                        string relativePath = Path.GetRelativePath(pack.PackDirectory, file.FullName)
                            .Replace('\\', '/');

                        var entry = archive.CreateEntry(relativePath, CompressionLevel.Fastest);

                        // Open with FileShare.ReadWrite so SQLite's lock is bypassed
                        await using var fileStream = new FileStream(
                            file.FullName,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.ReadWrite,
                            bufferSize: 81920,
                            useAsync: true);

                        await using var entryStream = entry.Open();
                        await fileStream.CopyToAsync(entryStream);

                        job.ProcessedFiles = i + 1;
                        job.Percent = allFiles.Count == 0 ? 100 : (int)Math.Round((i + 1) * 100.0 / allFiles.Count);
                    }
                }

                job.Percent = 100;
                job.CurrentFile = "Ready for download";
                job.State = "ready";
            }
            catch (Exception ex)
            {
                job.State = "failed";
                job.Error = ex.Message;
                try { if (System.IO.File.Exists(tempZipPath)) System.IO.File.Delete(tempZipPath); } catch { }
            }
        });

        return Ok(new { jobId });
    }

    [HttpGet("export/status/{jobId}")]
    public ActionResult<ExportJobStatus> GetExportStatus(string jobId)
    {
        if (!_exportJobs.TryGetValue(jobId, out var job))
            return NotFound(new { error = "Export job not found." });

        return Ok(job);
    }

    [HttpGet("export/download/{jobId}")]
    public IActionResult DownloadExport(string jobId)
    {
        if (!_exportJobs.TryRemove(jobId, out var job) || job.State != "ready" || string.IsNullOrEmpty(job.TempZipPath))
            return NotFound("Export file is not ready or has already been downloaded.");

        if (!System.IO.File.Exists(job.TempZipPath))
            return NotFound("Export temp file not found.");

        // Streams directly from disk (supports >2 GB) and deletes temp file on dispose
        var stream = new DeleteOnDisposeFileStream(job.TempZipPath);
        return File(stream, "application/octet-stream", $"{job.PackId}.docupack", enableRangeProcessing: false);
    }

    [HttpPost("import")]
    [RequestSizeLimit(5_368_709_120)] // 5 GB maximum bundle size
    public async Task<ActionResult<PackOperationResult>> ImportPack(IFormFile file, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            return BadRequest(new PackOperationResult(false, "No .docupack file received."));

        string ext = Path.GetExtension(file.FileName);
        if (!ext.Equals(".docupack", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new PackOperationResult(false, "Only .docupack or .zip files can be imported."));
        }

        // Keep temp directories on the SAME volume/drive as ContentRootPath to avoid cross-volume IOException
        string appTempRoot = Path.Combine(_env.ContentRootPath, ".temp");
        Directory.CreateDirectory(appTempRoot);

        string sessionGuid = Guid.NewGuid().ToString("N");
        string tempUploadPath = Path.Combine(appTempRoot, $"{sessionGuid}.tmp");
        string tempExtractPath = Path.Combine(appTempRoot, $"pack_extract_{sessionGuid}");

        try
        {
            // 1. Save uploaded file to local app temp folder
            await using (var stream = new FileStream(tempUploadPath, FileMode.Create))
            {
                await file.CopyToAsync(stream, ct);
            }

            // 2. Extract into temp folder to inspect manifest
            Directory.CreateDirectory(tempExtractPath);
            ZipFile.ExtractToDirectory(tempUploadPath, tempExtractPath);

            string manifestPath = Path.Combine(tempExtractPath, "pack.json");
            if (!System.IO.File.Exists(manifestPath))
            {
                return BadRequest(new PackOperationResult(false, "Invalid .docupack: missing pack.json manifest."));
            }

            string json = await System.IO.File.ReadAllTextAsync(manifestPath, ct);
            var manifest = JsonSerializer.Deserialize<PackManifest>(json);
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id))
            {
                return BadRequest(new PackOperationResult(false, "Invalid or corrupt manifest schema in archive."));
            }

            string librariesRoot = Path.Combine(_env.ContentRootPath, "Libraries");
            string targetPackDir = Path.Combine(librariesRoot, manifest.Id);

            if (Directory.Exists(targetPackDir))
            {
                return Conflict(new PackOperationResult(false, $"Library '{manifest.Id}' already exists. Delete it first before importing."));
            }

            // 3. Move/Copy directory into Libraries/
            CopyOrMoveDirectory(tempExtractPath, targetPackDir);

            // 4. Hot mount the newly imported pack into memory
            string appKeyPath = Path.Combine(_env.ContentRootPath, "app.key");
            string? appKeyToken = System.IO.File.Exists(appKeyPath) ? System.IO.File.ReadAllText(appKeyPath).Trim() : null;

            _packManager.MountPackDirectory(targetPackDir, appKeyToken);

            return Ok(new PackOperationResult(true, $"Successfully imported knowledge pack '{manifest.DisplayName}'.", manifest.Id));
        }
        finally
        {
            // Clean up temporary staging files
            if (System.IO.File.Exists(tempUploadPath))
            {
                try { System.IO.File.Delete(tempUploadPath); } catch { }
            }

            if (Directory.Exists(tempExtractPath))
            {
                try { Directory.Delete(tempExtractPath, recursive: true); } catch { }
            }
        }
    }

    [HttpDelete("packs/{packId}")]
    public ActionResult<PackOperationResult> DeletePack(string packId)
    {
        var pack = _packManager.GetPack(packId);
        if (pack is null)
            return NotFound(new PackOperationResult(false, $"Library '{packId}' does not exist."));

        string packTitle = pack.Manifest.DisplayName;
        bool deleted = _packManager.DeletePack(packId);

        if (deleted)
        {
            return Ok(new PackOperationResult(true, $"Library '{packTitle}' and all indexed files were permanently deleted."));
        }

        return StatusCode(StatusCodes.Status500InternalServerError,
            new PackOperationResult(false, $"Failed to release locks or delete directory for library '{packId}'."));
    }

    /// <summary>
    /// Safely moves a directory, falling back to recursive copy + delete if moving across volumes.
    /// </summary>
    private static void CopyOrMoveDirectory(string sourceDir, string targetDir)
    {
        try
        {
            Directory.Move(sourceDir, targetDir);
        }
        catch (IOException)
        {
            // Fallback for cross-volume scenarios
            Directory.CreateDirectory(targetDir);

            foreach (string file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                string relativePath = Path.GetRelativePath(sourceDir, file);
                string destFile = Path.Combine(targetDir, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
                System.IO.File.Copy(file, destFile, overwrite: true);
            }

            Directory.Delete(sourceDir, recursive: true);
        }
    }

    [HttpGet("{packId}/manifest")]
    public ActionResult<PackManifest> GetPackManifest(string packId)
    {
        var pack = _packManager.GetPack(packId);
        if (pack is null)
            return NotFound(new PackOperationResult(false, $"Pack '{packId}' not found."));

        return Ok(pack.Manifest);
    }

    [HttpPut("{packId}/manifest")]
    public async Task<ActionResult<PackOperationResult>> UpdatePackManifest(
        string packId,
        [FromBody] UpdatePackManifestRequest request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return BadRequest(new PackOperationResult(false, "Invalid configuration. Display Name and System Prompt are required."));

        var pack = _packManager.GetPack(packId);
        if (pack is null)
            return NotFound(new PackOperationResult(false, $"Pack '{packId}' not found."));

        string manifestPath = Path.Combine(pack.PackDirectory, "pack.json");
        if (!System.IO.File.Exists(manifestPath))
            return NotFound(new PackOperationResult(false, $"pack.json not found in '{pack.PackDirectory}'."));

        try
        {
            // 1. Read existing manifest to preserve untouched properties (Id, RagSettings)
            string currentJson = await System.IO.File.ReadAllTextAsync(manifestPath, ct);
            var manifest = JsonSerializer.Deserialize<PackManifest>(currentJson) ?? pack.Manifest;

            // 2. Parse sample queries from comma/newline delimited text
            var queries = (request.SampleQueriesCsv ?? string.Empty)
                .Split(new[] { ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // 3. Update the 4 editable fields
            manifest.DisplayName = request.DisplayName.Trim();
            manifest.Description = request.Description?.Trim() ?? string.Empty;
            manifest.SystemPrompt = request.SystemPrompt.Trim();
            manifest.SampleQueries = queries;

            // 4. Save updated manifest to pack.json
            var options = new JsonSerializerOptions { WriteIndented = true };
            string updatedJson = JsonSerializer.Serialize(manifest, options);
            await System.IO.File.WriteAllTextAsync(manifestPath, updatedJson, ct);

            // 5. Hot-remount the pack into KnowledgePackManager so the UI and chat engine update immediately
            string appKeyPath = Path.Combine(_env.ContentRootPath, "app.key");
            string? appKeyToken = System.IO.File.Exists(appKeyPath) ? System.IO.File.ReadAllText(appKeyPath).Trim() : null;
            _packManager.MountPackDirectory(pack.PackDirectory, appKeyToken);

            return Ok(new PackOperationResult(true, $"Updated configuration for '{manifest.DisplayName}'.", packId));
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError,
                new PackOperationResult(false, $"Error updating pack.json: {ex.Message}"));
        }
    }
}