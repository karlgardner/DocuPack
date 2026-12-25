namespace DocuPack.Web.Models;

public sealed class AiProviderSettings
{
    /// <summary>
    /// Supported values: "InProcess" or "OpenAI"
    /// </summary>
    public string ActiveProvider { get; set; } = "InProcess";

    public string OpenAiApiKey { get; set; } = "";
    public string OpenAiModel { get; set; } = "gpt-4o-mini";
    public string OpenAiEndpoint { get; set; } = "https://api.openai.com/v1";
}