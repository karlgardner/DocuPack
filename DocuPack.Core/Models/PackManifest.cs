using System.Text.Json.Serialization;

namespace DocuPack.Core.Models;

/// <summary>
/// Represents the configuration schema stored in pack.json for each subject library.
/// </summary>
public sealed class PackManifest
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("systemPrompt")]
    public string SystemPrompt { get; set; } = string.Empty;

    [JsonPropertyName("sampleQueries")]
    public List<string> SampleQueries { get; set; } = [];

    [JsonPropertyName("ragSettings")]
    public PackRagSettings RagSettings { get; set; } = new();
}

public sealed class PackRagSettings
{
    [JsonPropertyName("topK")]
    public int TopK { get; set; } = 4;

    [JsonPropertyName("minRelevance")]
    public float MinRelevance { get; set; } = 0.35f;

    [JsonPropertyName("useHybrid")]
    public bool UseHybrid { get; set; } = true;

    [JsonPropertyName("vectorWeight")]
    public float VectorWeight { get; set; } = 0.5f;

    [JsonPropertyName("keywordWeight")]
    public float KeywordWeight { get; set; } = 0.5f;
}