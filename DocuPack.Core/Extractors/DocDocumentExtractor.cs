using System.Runtime.CompilerServices;
using System.Text;
using DocuPack.Core.Models;

namespace DocuPack.Core.Extractors;

/// <summary>
/// Native extractor for legacy Word 97-2003 (.doc) binary files.
/// Extracts printable text runs and paragraphs without external dependencies or COM interop.
/// </summary>
public sealed class DocDocumentExtractor : IDocumentExtractor
{
    public bool CanHandle(string ext) => ext.Equals(".doc", StringComparison.OrdinalIgnoreCase);

    public async IAsyncEnumerable<ExtractedSection> ExtractSectionsAsync(
        string filePath,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string fileName = Path.GetFileName(filePath);
        string title = Path.GetFileNameWithoutExtension(filePath);

        byte[] fileBytes = await File.ReadAllBytesAsync(filePath, cancellationToken);
        var paragraphs = ExtractTextParagraphs(fileBytes, cancellationToken);

        int paragraphIndex = 0;
        foreach (var text in paragraphs)
        {
            if (string.IsNullOrWhiteSpace(text))
                continue;

            paragraphIndex++;
            yield return new ExtractedSection(
                DocumentTitle: title,
                FileName: fileName,
                FileExtension: ".doc",
                LocationIndex: paragraphIndex,
                LocationLabel: $"Paragraph {paragraphIndex}",
                Text: text
            );
        }
    }

    private static List<string> ExtractTextParagraphs(byte[] bytes, CancellationToken ct)
    {
        var paragraphs = new List<string>();
        var currentBlock = new StringBuilder();

        // Scan for 16-bit Unicode characters common in OLE2 WordDocument streams
        int index = 0;
        while (index < bytes.Length - 1)
        {
            ct.ThrowIfCancellationRequested();

            char c = (char)(bytes[index] | (bytes[index + 1] << 8));

            if (c == '\r' || c == '\n')
            {
                if (currentBlock.Length >= 20) // Filter out binary noise fragments
                {
                    paragraphs.Add(currentBlock.ToString().Trim());
                    currentBlock.Clear();
                }
                index += 2;
                continue;
            }

            // Keep standard printable characters, punctuation, and common whitespace
            if ((c >= 32 && c <= 126) || char.IsLetterOrDigit(c) || char.IsPunctuation(c) || c == ' ' || c == '\t')
            {
                currentBlock.Append(c);
            }
            else
            {
                if (currentBlock.Length >= 40)
                {
                    paragraphs.Add(currentBlock.ToString().Trim());
                }
                currentBlock.Clear();
            }

            index += 2;
        }

        if (currentBlock.Length >= 20)
        {
            paragraphs.Add(currentBlock.ToString().Trim());
        }

        // Fallback: If 16-bit scan yielded minimal content, perform 8-bit ANSI scan
        if (paragraphs.Count == 0)
        {
            currentBlock.Clear();
            for (int i = 0; i < bytes.Length; i++)
            {
                ct.ThrowIfCancellationRequested();

                byte b = bytes[i];
                if (b == '\r' || b == '\n')
                {
                    if (currentBlock.Length >= 20)
                    {
                        paragraphs.Add(currentBlock.ToString().Trim());
                        currentBlock.Clear();
                    }
                    continue;
                }

                if (b >= 32 && b <= 126)
                {
                    currentBlock.Append((char)b);
                }
                else
                {
                    if (currentBlock.Length >= 40)
                    {
                        paragraphs.Add(currentBlock.ToString().Trim());
                    }
                    currentBlock.Clear();
                }
            }

            if (currentBlock.Length >= 20)
            {
                paragraphs.Add(currentBlock.ToString().Trim());
            }
        }

        return paragraphs;
    }
}