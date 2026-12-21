using System.Runtime.CompilerServices;
using DocuPack.Core.Models;

namespace DocuPack.Core.Extractors;

public interface IDocumentExtractor
{
    bool CanHandle(string fileExtension);

    IAsyncEnumerable<ExtractedSection> ExtractSectionsAsync(
        string filePath,
        [EnumeratorCancellation] CancellationToken cancellationToken = default);
}