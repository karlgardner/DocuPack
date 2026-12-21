namespace DocuPack.Engine.Storage;

public sealed record SearchResult(
    string Id,
    string Text,
    float Similarity,
    IReadOnlyDictionary<string, object?> Metadata
);