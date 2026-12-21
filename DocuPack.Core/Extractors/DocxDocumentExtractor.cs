using System.Runtime.CompilerServices;
using DocuPack.Core.Models;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace DocuPack.Core.Extractors;

public sealed class DocxDocumentExtractor : IDocumentExtractor
{
    public bool CanHandle(string ext) => ext.Equals(".docx", StringComparison.OrdinalIgnoreCase);

    public async IAsyncEnumerable<ExtractedSection> ExtractSectionsAsync(
        string filePath,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string fileName = Path.GetFileName(filePath);
        string title = Path.GetFileNameWithoutExtension(filePath);

        using var wordDoc = WordprocessingDocument.Open(filePath, isEditable: false);
        var body = wordDoc.MainDocumentPart?.Document?.Body;
        if (body is null) yield break;

        int paragraphIndex = 0;
        foreach (var p in body.Elements<Paragraph>())
        {
            cancellationToken.ThrowIfCancellationRequested();

            string text = p.InnerText;
            if (string.IsNullOrWhiteSpace(text))
                continue;

            paragraphIndex++;
            yield return new ExtractedSection(
                DocumentTitle: title,
                FileName: fileName,
                FileExtension: ".docx",
                LocationIndex: paragraphIndex,
                LocationLabel: $"Paragraph {paragraphIndex}",
                Text: text.Trim()
            );
        }

        await Task.CompletedTask;
    }
}