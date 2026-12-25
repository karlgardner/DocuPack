using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocuPack.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;

namespace DocuPack.Web.Components.Pages;

public partial class AiSettings : ComponentBase
{
    [Inject] private IWebHostEnvironment Env { get; set; } = default!;
    [Inject] private HttpClient Http { get; set; } = default!;

    private AppLicenseStatus? licenseInfo;
    private AiProviderSettings settings = new();
    private bool isSaving;
    private bool isTesting;
    private bool testSucceeded;
    private string? testMessage;
    private string? errorMessage;
    private string? successMessage;

    private bool isProLicensed => licenseInfo?.IsProOrCommercial ?? false;
    private string effectiveProvider => isProLicensed && settings.ActiveProvider == "OpenAI" ? "OpenAI" : "InProcess";

    private string SettingsFilePath => Path.Combine(Env.ContentRootPath, "ai-provider.json");

    protected override async Task OnInitializedAsync()
    {
        try
        {
            licenseInfo = await Http.GetFromJsonAsync<AppLicenseStatus>("api/knowledge/license");
        }
        catch
        {
            licenseInfo = null;
        }

        LoadSettings();

        // Enforce In-Process lock if license is not Pro/Commercial
        if (!isProLicensed)
        {
            settings.ActiveProvider = "InProcess";
        }
    }

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                string json = File.ReadAllText(SettingsFilePath);
                settings = JsonSerializer.Deserialize<AiProviderSettings>(json) ?? new AiProviderSettings();
            }
        }
        catch
        {
            settings = new AiProviderSettings();
        }
    }

    private void SelectProvider(string provider)
    {
        errorMessage = null;
        successMessage = null;
        testMessage = null;

        if (provider == "OpenAI" && !isProLicensed)
        {
            settings.ActiveProvider = "InProcess";
            errorMessage = "OpenAI provider requires a Pro or Commercial license.";
            return;
        }

        settings.ActiveProvider = provider;
    }

    private async Task TestConnectionAsync()
    {
        errorMessage = null;
        successMessage = null;
        testMessage = null;
        testSucceeded = false;

        if (!isProLicensed)
        {
            testMessage = "OpenAI provider testing requires a Pro or Commercial license.";
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.OpenAiApiKey))
        {
            testMessage = "Please enter an API key before testing the connection.";
            return;
        }

        string endpoint = (string.IsNullOrWhiteSpace(settings.OpenAiEndpoint)
            ? "https://api.openai.com/v1"
            : settings.OpenAiEndpoint).Trim().TrimEnd('/');

        string model = string.IsNullOrWhiteSpace(settings.OpenAiModel)
            ? "gpt-4o-mini"
            : settings.OpenAiModel.Trim();

        string url = $"{endpoint}/chat/completions";

        isTesting = true;
        StateHasChanged();

        var sw = Stopwatch.StartNew();
        try
        {
            using var testClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

            var payload = new
            {
                model,
                messages = new[] { new { role = "user", content = "ping" } },
                max_tokens = 1
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.OpenAiApiKey.Trim());

            using var response = await testClient.SendAsync(request);
            sw.Stop();

            if (response.IsSuccessStatusCode)
            {
                testSucceeded = true;
                testMessage = $"Connection successful! Endpoint responded in {sw.ElapsedMilliseconds} ms using model '{model}'.";
            }
            else
            {
                string body = await response.Content.ReadAsStringAsync();
                string detail = body.Length > 240 ? $"{body[..240]}..." : body;
                testMessage = $"Connection failed (HTTP {(int)response.StatusCode} {response.ReasonPhrase}): {detail}";
            }
        }
        catch (TaskCanceledException)
        {
            sw.Stop();
            testMessage = $"Connection timed out after {sw.Elapsed.TotalSeconds:N1}s reaching '{url}'.";
        }
        catch (Exception ex)
        {
            sw.Stop();
            testMessage = $"Connection error: {ex.Message}";
        }
        finally
        {
            isTesting = false;
            StateHasChanged();
        }
    }

    private async Task SaveSettingsAsync()
    {
        errorMessage = null;
        successMessage = null;
        testMessage = null;
        isSaving = true;

        try
        {
            if (!isProLicensed)
            {
                settings.ActiveProvider = "InProcess";
            }

            if (settings.ActiveProvider == "OpenAI")
            {
                if (string.IsNullOrWhiteSpace(settings.OpenAiApiKey))
                {
                    errorMessage = "Please enter an OpenAI API key before activating the OpenAI provider.";
                    return;
                }

                if (string.IsNullOrWhiteSpace(settings.OpenAiModel))
                {
                    settings.OpenAiModel = "gpt-4o-mini";
                }

                if (string.IsNullOrWhiteSpace(settings.OpenAiEndpoint))
                {
                    settings.OpenAiEndpoint = "https://api.openai.com/v1";
                }
            }

            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(SettingsFilePath, json);

            successMessage = isProLicensed
                ? $"Settings saved. Active provider is now {(settings.ActiveProvider == "OpenAI" ? "OpenAI" : "Local In-Process AI")}."
                : "Settings saved. Non-Pro installations remain locked to Local In-Process AI.";
        }
        catch (Exception ex)
        {
            errorMessage = $"Failed to save AI provider settings: {ex.Message}";
        }
        finally
        {
            isSaving = false;
        }
    }
}