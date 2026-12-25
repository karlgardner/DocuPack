namespace DocuPack.Web.Models;

public sealed record AskRequest(
    string PackId,
    string Question,
    bool UseHybrid = true
);

public sealed record SourceCitation(
    string BookTitle,
    string FileName,
    string FileExtension,
    int LocationIndex,
    string LocationLabel,
    string Excerpt,
    float RelevanceScore,
    string ActionUrl
);

public sealed record AskResponse(
    string Answer,
    IReadOnlyList<SourceCitation> Citations
);

public sealed record PackSummary(
    string Id,
    string DisplayName,
    string Description,
    bool IsLicensed,
    string? LicenseStatus,
    IReadOnlyList<string> SampleQueries
);