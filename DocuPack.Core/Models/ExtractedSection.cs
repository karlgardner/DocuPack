namespace DocuPack.Core.Models;

/// <summary>
/// Represents a raw structural slice extracted from a source document prior to chunking.
/// </summary>
/// <param name="DocumentTitle">Display-friendly title (usually filename without extension).</param>
/// <param name="FileName">Exact file name including extension (e.g., 'survival_manual.pdf').</param>
/// <param name="FileExtension">File extension in lowercase including dot (e.g., '.pdf').</param>
/// <param name="LocationIndex">1-based page number for PDF, paragraph index for DOCX/DOC, or line number for TXT.</param>
/// <param name="LocationLabel">Human-readable label for UI (e.g., 'Page 42', 'Paragraph 18', 'Line 105').</param>
/// <param name="Text">Extracted plain text content.</param>
public sealed record ExtractedSection(
    string DocumentTitle,
    string FileName,
    string FileExtension,
    int LocationIndex,
    string LocationLabel,
    string Text
);