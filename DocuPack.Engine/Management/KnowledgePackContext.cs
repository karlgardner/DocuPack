using DocuPack.Core.Models;
using DocuPack.Engine.Storage;

namespace DocuPack.Engine.Management;

public sealed record KnowledgePackContext(
    PackManifest Manifest,
    string PackDirectory,
    string DatabasePath,
    string DocsDirectory,
    bool IsLicensed,
    string? LicenseStatusMessage,
    SqlitePackVectorStore VectorStore
);