using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DocuPack.Core.Licensing;
using DocuPack.Web.Models;
using Microsoft.Extensions.AI;

namespace DocuPack.Web.Services;

public sealed class DynamicChatClient : IChatClient, IDisposable
{
    private readonly IChatClient? _inProcessClient;
    private readonly OfflineLicenseVerifier? _licenseVerifier;
    private readonly string _settingsPath;
    private readonly string _appKeyPath;
    private readonly HttpClient _httpClient;

    private readonly object _cacheLock = new();
    private DateTime _lastSettingsWriteUtc = DateTime.MinValue;
    private AiProviderSettings _cachedSettings = new();

    public DynamicChatClient(
        IChatClient? inProcessClient,
        OfflineLicenseVerifier? licenseVerifier,
        string contentRootPath)
    {
        _inProcessClient = inProcessClient;
        _licenseVerifier = licenseVerifier;
        _settingsPath = Path.Combine(contentRootPath, "ai-provider.json");
        _appKeyPath = Path.Combine(contentRootPath, "app.key");
        _httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    }

    public ChatClientMetadata Metadata =>
        new("DocuPack.DynamicChatClient", null, GetCurrentSettings().OpenAiModel);

    private bool IsProOrCommercialLicensed()
    {
        if (_licenseVerifier is null || !File.Exists(_appKeyPath))
        {
            return false;
        }

        try
        {
            string token = File.ReadAllText(_appKeyPath).Trim();
            return _licenseVerifier.IsProOrCommercial(token);
        }
        catch
        {
            return false;
        }
    }

    private AiProviderSettings GetCurrentSettings()
    {
        lock (_cacheLock)
        {
            if (!File.Exists(_settingsPath))
            {
                return _cachedSettings;
            }

            try
            {
                var lastWrite = File.GetLastWriteTimeUtc(_settingsPath);
                if (lastWrite != _lastSettingsWriteUtc)
                {
                    string json = File.ReadAllText(_settingsPath);
                    _cachedSettings = JsonSerializer.Deserialize<AiProviderSettings>(json) ?? new AiProviderSettings();
                    _lastSettingsWriteUtc = lastWrite;
                }
            }
            catch
            {
                // Keep last known good settings if file is mid-write
            }

            return _cachedSettings;
        }
    }

    private bool ShouldUseOpenAi(out AiProviderSettings settings)
    {
        settings = GetCurrentSettings();
        return IsProOrCommercialLicensed()
               && string.Equals(settings.ActiveProvider, "OpenAI", StringComparison.OrdinalIgnoreCase)
               && !string.IsNullOrWhiteSpace(settings.OpenAiApiKey);
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (!ShouldUseOpenAi(out _))
        {
            if (_inProcessClient is null)
            {
                throw new InvalidOperationException("Local In-Process AI model is not loaded.");
            }

            return await _inProcessClient.GetResponseAsync(messages, options, cancellationToken);
        }

        var sb = new StringBuilder();
        await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            sb.Append(update.Text);
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, sb.ToString()));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!ShouldUseOpenAi(out var settings))
        {
            if (_inProcessClient is null)
            {
                yield return new ChatResponseUpdate(
                    ChatRole.Assistant,
                    "Local In-Process AI model is not loaded. Verify models/phi-3.5-mini-onnx/ or configure OpenAI with a Pro license.");
                yield break;
            }

            await foreach (var update in _inProcessClient.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                yield return update;
            }

            yield break;
        }

        string endpoint = (settings.OpenAiEndpoint ?? "https://api.openai.com/v1").TrimEnd('/');
        string url = $"{endpoint}/chat/completions";
        string model = string.IsNullOrWhiteSpace(settings.OpenAiModel) ? "gpt-4o-mini" : settings.OpenAiModel.Trim();

        var openAiMessages = messages.Select(m => new
        {
            role = m.Role == ChatRole.System ? "system"
                 : m.Role == ChatRole.User ? "user"
                 : "assistant",
            content = m.Text ?? string.Empty
        }).ToList();

        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = openAiMessages,
            ["stream"] = true
        };

        if (options?.MaxOutputTokens is int maxTokens)
        {
            payload["max_tokens"] = maxTokens;
        }

        if (options?.Temperature is float temp)
        {
            payload["temperature"] = temp;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.OpenAiApiKey.Trim());

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            string errBody = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"OpenAI API error ({(int)response.StatusCode}): {errBody}");
        }

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                break;
            }

            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            string data = line[5..].Trim();
            if (string.IsNullOrEmpty(data) || data == "[DONE]")
            {
                break;
            }

            string? deltaText = ExtractDeltaText(data);
            if (!string.IsNullOrEmpty(deltaText))
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, deltaText);
            }
        }
    }

    private static string? ExtractDeltaText(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0)
            {
                var first = choices[0];
                if (first.TryGetProperty("delta", out var delta) &&
                    delta.TryGetProperty("content", out var content) &&
                    content.ValueKind == JsonValueKind.String)
                {
                    return content.GetString();
                }
            }
        }
        catch
        {
            // Ignore malformed SSE chunks
        }

        return null;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        _inProcessClient?.GetService(serviceType, serviceKey);

    public void Dispose()
    {
        _httpClient.Dispose();
        if (_inProcessClient is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}