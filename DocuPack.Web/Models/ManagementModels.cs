using System;
using System.ComponentModel.DataAnnotations;

namespace DocuPack.Web.Models;

public sealed record DocumentItemSummary(
    string FileName,
    string FileExtension,
    long FileSizeBytes,
    int ChunkCount,
    DateTime IndexedAtUtc,
    string ViewUrl
);

public sealed class CreatePackRequest
{
    [Required]
    [StringLength(50, MinimumLength = 2)]
    public string DisplayName { get; set; } = string.Empty;

    [Required]
    [RegularExpression("^[a-z0-9_-]+$", ErrorMessage = "ID must contain only lowercase letters, numbers, dashes, or underscores.")]
    public string Id { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    [Required]
    public string SystemPrompt { get; set; } = """
        You are a knowledgeable technical assistant.
        Answer the user's questions clearly, accurately, and authoritatively using only the provided context.
        Always cite the document name and page/section number for procedures and facts.
        """;

    public string SampleQueriesCsv { get; set; } = string.Empty;
}

public sealed record PackOperationResult(
    bool Success,
    string Message,
    string? PackId = null
);

/// <summary>
/// Represents the validated application license status displayed across page headers.
/// </summary>
public sealed record AppLicenseStatus(
    bool IsLicensed,
    string Edition,
    string Licensee,
    string Email,
    DateTime? ExpiresUtc,
    bool IsProOrCommercial,
    string StatusDisplay
);

public sealed class UpdatePackManifestRequest
{
    [Required]
    [StringLength(100, MinimumLength = 2)]
    public string DisplayName { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    [Required]
    public string SystemPrompt { get; set; } = string.Empty;

    public string SampleQueriesCsv { get; set; } = string.Empty;
}