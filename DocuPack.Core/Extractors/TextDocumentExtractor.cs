using System.Runtime.CompilerServices;
using System.Text;
using DocuPack.Core.Models;

namespace DocuPack.Core.Extractors;

public sealed class TextDocumentExtractor : IDocumentExtractor
{
    public bool CanHandle(string ext) => ext.Equals(".txt", StringComparison.OrdinalIgnoreCase);

    public async IAsyncEnumerable<ExtractedSection> ExtractSectionsAsync(
        string filePath,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string fileName = Path.GetFileName(filePath);
        string title = Path.GetFileNameWithoutExtension(filePath);

        using var reader = new StreamReader(filePath);
        int lineNumber = 0;
        var block = new StringBuilder();
        int blockStartLine = 1;

        while (!reader.EndOfStream)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken);
            lineNumber++;

            if (string.IsNullOrWhiteSpace(line))
            {
                if (block.Length > 0)
                {
                    yield return new ExtractedSection(
                        DocumentTitle: title,
                        FileName: fileName,
                        FileExtension: ".txt",
                        LocationIndex: blockStartLine,
                        LocationLabel: $"Line {blockStartLine}",
                        Text: block.ToString().Trim()
                    );
                    block.Clear();
                }
                blockStartLine = lineNumber + 1;
                continue;
            }

            block.AppendLine(line);
        }

        if (block.Length > 0)
        {
            yield return new ExtractedSection(
                DocumentTitle: title,
                FileName: fileName,
                FileExtension: ".txt",
                LocationIndex: blockStartLine,
                LocationLabel: $"Line {blockStartLine}",
                Text: block.ToString().Trim()
            );
        }
    }
}