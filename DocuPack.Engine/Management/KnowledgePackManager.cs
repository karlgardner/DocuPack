using System.Collections.Concurrent;
using System.Text.Json;
using DocuPack.Core.Licensing;
using DocuPack.Core.Models;
using DocuPack.Engine.Storage;

namespace DocuPack.Engine.Management;

public sealed class KnowledgePackManager
{
    private readonly string _librariesRoot;
    private readonly OfflineLicenseVerifier? _licenseVerifier;
    private readonly ConcurrentDictionary<string, KnowledgePackContext> _activePacks = new(StringComparer.OrdinalIgnoreCase);

    public KnowledgePackManager(string librariesRoot, OfflineLicenseVerifier? licenseVerifier = null)
    {
        _librariesRoot = librariesRoot;
        _licenseVerifier = licenseVerifier;

        if (!Directory.Exists(_librariesRoot))
        {
            Directory.CreateDirectory(_librariesRoot);
        }
    }

    public IReadOnlyCollection<KnowledgePackContext> GetAvailablePacks() => _activePacks.Values.ToList();

    public KnowledgePackContext? GetPack(string packId)
    {
        _activePacks.TryGetValue(packId, out var pack);
        return pack;
    }

    /// <summary>
    /// Scans Libraries/ directory, reads pack.json manifests, checks pack.lic, and builds vector store handles.
    /// </summary>
    public void DiscoverAndMountPacks(string? applicationKeyToken = null, string? hardwareId = null)
    {
        bool isProUser = _licenseVerifier?.IsProOrCommercial(applicationKeyToken, hardwareId) ?? false;

        var directories = Directory.GetDirectories(_librariesRoot);

        foreach (var dir in directories)
        {
            string manifestPath = Path.Combine(dir, "pack.json");
            if (!File.Exists(manifestPath))
                continue;

            try
            {
                string json = File.ReadAllText(manifestPath);
                var manifest = JsonSerializer.Deserialize<PackManifest>(json);
                if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id))
                    continue;

                string dbPath = Path.Combine(dir, "library.db");
                string docsDir = Path.Combine(dir, "docs");
                string licensePath = Path.Combine(dir, "pack.lic");

                bool isLicensed = false;
                string? licenseStatus = null;

                // 1. Pro / Commercial App Key automatically unlocks ALL libraries (no pack.lic required)
                if (isProUser)
                {
                    isLicensed = true;
                    licenseStatus = "Unlocked via Pro License";
                }
                // 2. Otherwise, check for pack-specific license token (pack.lic)
                else if (_licenseVerifier is not null)
                {
                    if (File.Exists(licensePath))
                    {
                        string token = File.ReadAllText(licensePath).Trim();
                        var check = _licenseVerifier.VerifyPackLicense(token, manifest.Id);
                        isLicensed = check.IsValid;
                        licenseStatus = check.IsValid ? "Valid License" : check.FailureReason;
                    }
                    else
                    {
                        isLicensed = false;
                        licenseStatus = "License key (pack.lic) missing.";
                    }
                }
                else
                {
                    // If verifier is omitted (local developer mode), consider all packs unlocked
                    isLicensed = true;
                    licenseStatus = "Active (Dev Mode)";
                }

                var vectorStore = new SqlitePackVectorStore(dbPath);

                var context = new KnowledgePackContext(
                    Manifest: manifest,
                    PackDirectory: dir,
                    DatabasePath: dbPath,
                    DocsDirectory: docsDir,
                    IsLicensed: isLicensed,
                    LicenseStatusMessage: licenseStatus,
                    VectorStore: vectorStore
                );

                _activePacks[manifest.Id] = context;
            }
            catch
            {
                // Gracefully ignore corrupt pack folders
            }
        }
    }

    /// <summary>
    /// Closes database connections, wipes the library directory, and removes it from active memory.
    /// </summary>
    public bool DeletePack(string packId)
    {
        if (!_activePacks.TryRemove(packId, out var context))
            return false;

        // Force SQLite connection pools to release any open file locks
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        GC.Collect();
        GC.WaitForPendingFinalizers();

        if (Directory.Exists(context.PackDirectory))
        {
            Directory.Delete(context.PackDirectory, recursive: true);
        }

        return true;
    }

    /// <summary>
    /// Inspects and mounts a single newly created or imported pack directory.
    /// </summary>
    public bool MountPackDirectory(string packDirectory, string? applicationKeyToken = null, string? hardwareId = null)
    {
        string manifestPath = Path.Combine(packDirectory, "pack.json");
        if (!File.Exists(manifestPath))
            return false;

        try
        {
            string json = File.ReadAllText(manifestPath);
            var manifest = JsonSerializer.Deserialize<PackManifest>(json);
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id))
                return false;

            bool isProUser = _licenseVerifier?.IsProOrCommercial(applicationKeyToken, hardwareId) ?? false;
            string dbPath = Path.Combine(packDirectory, "library.db");
            string docsDir = Path.Combine(packDirectory, "docs");
            string licensePath = Path.Combine(packDirectory, "pack.lic");

            bool isLicensed = false;
            string? licenseStatus = null;

            if (isProUser)
            {
                isLicensed = true;
                licenseStatus = "Unlocked via Pro License";
            }
            else if (_licenseVerifier is not null)
            {
                if (File.Exists(licensePath))
                {
                    string token = File.ReadAllText(licensePath).Trim();
                    var check = _licenseVerifier.VerifyPackLicense(token, manifest.Id);
                    isLicensed = check.IsValid;
                    licenseStatus = check.IsValid ? "Valid License" : check.FailureReason;
                }
                else
                {
                    isLicensed = false;
                    licenseStatus = "License key (pack.lic) missing.";
                }
            }
            else
            {
                isLicensed = true;
                licenseStatus = "Active (Dev Mode)";
            }

            var vectorStore = new Storage.SqlitePackVectorStore(dbPath);

            var context = new KnowledgePackContext(
                Manifest: manifest,
                PackDirectory: packDirectory,
                DatabasePath: dbPath,
                DocsDirectory: docsDir,
                IsLicensed: isLicensed,
                LicenseStatusMessage: licenseStatus,
                VectorStore: vectorStore
            );

            _activePacks[manifest.Id] = context;
            return true;
        }
        catch
        {
            return false;
        }
    }

}