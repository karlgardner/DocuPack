using System.Runtime.CompilerServices;
using DocuPack.Core.Models;
using UglyToad.PdfPig;

namespace DocuPack.Core.Extractors;

public sealed class PdfDocumentExtractor : IDocumentExtractor
{
    public bool CanHandle(string ext) => ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    public async IAsyncEnumerable<ExtractedSection> ExtractSectionsAsync(
        string filePath,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string fileName = Path.GetFileName(filePath);
        string bookTitle = Path.GetFileNameWithoutExtension(filePath);

        using var document = PdfDocument.Open(filePath);

        foreach (var page in document.GetPages())
        {
            cancellationToken.ThrowIfCancellationRequested();

            string text = page.Text;
            if (string.IsNullOrWhiteSpace(text))
                continue;

            yield return new ExtractedSection(
                DocumentTitle: bookTitle,
                FileName: fileName,
                FileExtension: ".pdf",
                LocationIndex: page.Number,
                LocationLabel: $"Page {page.Number}",
                Text: text.Trim()
            );
        }

        await Task.CompletedTask;
    }
}