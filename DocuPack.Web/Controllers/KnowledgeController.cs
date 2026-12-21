using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DocuPack.Core.Licensing;
using DocuPack.Core.Models;
using DocuPack.Engine.Embeddings;
using DocuPack.Engine.Management;
using DocuPack.Web.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.AI;

namespace DocuPack.Web.Controllers;

[ApiController]
[Route("api/[controller]")]
public class KnowledgeController : ControllerBase
{
    private readonly KnowledgePackManager _packManager;
    private readonly OnnxEmbeddingGenerator _embedder;
    private readonly IChatClient _chatClient;
    private readonly IWebHostEnvironment _env;

    public KnowledgeController(
        KnowledgePackManager packManager,
        OnnxEmbeddingGenerator embedder,
        IChatClient chatClient,
        IWebHostEnvironment env)
    {
        _packManager = packManager;
        _embedder = embedder;
        _chatClient = chatClient;
        _env = env;
    }

    [HttpGet("license")]
    public ActionResult<AppLicenseStatus> GetLicenseStatus()
    {
        string appKeyPath = Path.Combine(_env.ContentRootPath, "app.key");
        string publicPemPath = Path.Combine(_env.ContentRootPath, "public_key.pem");

        if (!System.IO.File.Exists(appKeyPath) || !System.IO.File.Exists(publicPemPath))
        {
            return Ok(new AppLicenseStatus(
                IsLicensed: false,
                Edition: "Community",
                Licensee: "Unregistered",
                Email: string.Empty,
                ExpiresUtc: null,
                IsProOrCommercial: false,
                StatusDisplay: "Standard / Community"
            ));
        }

        try
        {
            var verifier = new OfflineLicenseVerifier(System.IO.File.ReadAllText(publicPemPath));
            string rawToken = System.IO.File.ReadAllText(appKeyPath).Trim();
            var check = verifier.VerifyApplicationLicense(rawToken);

            if (check.IsValid && check.Payload is ApplicationLicensePayload payload)
            {
                bool isPro = verifier.IsProOrCommercial(rawToken);
                return Ok(new AppLicenseStatus(
                    IsLicensed: true,
                    Edition: payload.Edition,
                    Licensee: payload.Licensee,
                    Email: payload.Email,
                    ExpiresUtc: payload.ExpiresUtc,
                    IsProOrCommercial: isPro,
                    StatusDisplay: $"{payload.Edition} License ({payload.Licensee})"
                ));
            }

            return Ok(new AppLicenseStatus(
                IsLicensed: false,
                Edition: "Invalid",
                Licensee: "None",
                Email: string.Empty,
                ExpiresUtc: null,
                IsProOrCommercial: false,
                StatusDisplay: $"Invalid License: {check.FailureReason}"
            ));
        }
        catch (Exception ex)
        {
            return Ok(new AppLicenseStatus(
                IsLicensed: false,
                Edition: "Error",
                Licensee: "None",
                Email: string.Empty,
                ExpiresUtc: null,
                IsProOrCommercial: false,
                StatusDisplay: $"Error: {ex.Message}"
            ));
        }
    }

    [HttpGet("packs")]
    public ActionResult<IReadOnlyList<PackSummary>> GetPacks()
    {
        var packs = _packManager.GetAvailablePacks().Select(p => new PackSummary(
            p.Manifest.Id,
            p.Manifest.DisplayName,
            p.Manifest.Description,
            p.IsLicensed,
            p.LicenseStatusMessage,
            p.Manifest.SampleQueries
        )).ToList();

        return Ok(packs);
    }

    [HttpPost("ask")]
    public async Task<ActionResult<AskResponse>> Ask([FromBody] AskRequest request, CancellationToken ct)
    {
        var pack = _packManager.GetPack(request.PackId);
        if (pack is null)
        {
            return NotFound($"Knowledge pack '{request.PackId}' not found.");
        }

        if (!pack.IsLicensed)
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                new AskResponse($"This pack is locked: {pack.LicenseStatusMessage}", []));
        }

        // 1. Generate Query Vector in-process
        var queryEmbeddings = await _embedder.GenerateAsync([request.Question], cancellationToken: ct);
        var queryVector = queryEmbeddings.First().Vector;

        // 2. Perform Hybrid Search (SIMD Cosine + FTS5 BM25)
        var matches = await pack.VectorStore.HybridSearchAsync(
            queryVector,
            request.Question,
            topK: pack.Manifest.RagSettings.TopK,
            minRelevance: pack.Manifest.RagSettings.MinRelevance,
            useHybrid: request.UseHybrid && pack.Manifest.RagSettings.UseHybrid,
            ct: ct);

        if (matches.Count == 0)
        {
            return Ok(new AskResponse(
                $"No relevant documentation was found in the '{pack.Manifest.DisplayName}' library.",
                []));
        }

        // 3. Format Citations and Prompt Context
        var citations = new List<SourceCitation>();
        var contextBuilder = new StringBuilder();

        foreach (var match in matches)
        {
            var meta = match.Metadata;

            string title = GetMetaString(meta, "title") ?? "Document";
            string file = GetMetaString(meta, "file") ?? string.Empty;
            string ext = GetMetaString(meta, "ext") ?? ".pdf";
            int locationIndex = GetMetaInt(meta, "locationIndex", defaultValue: 1);
            string locationLabel = GetMetaString(meta, "locationLabel") ?? $"Page {locationIndex}";

            string actionUrl = ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                ? $"/api/documents/{pack.Manifest.Id}/{Uri.EscapeDataString(file)}#page={locationIndex}"
                : $"/api/documents/{pack.Manifest.Id}/{Uri.EscapeDataString(file)}";

            citations.Add(new SourceCitation(
                BookTitle: title,
                FileName: file,
                FileExtension: ext,
                LocationIndex: locationIndex,
                LocationLabel: locationLabel,
                Excerpt: match.Text,
                RelevanceScore: match.Similarity,
                ActionUrl: actionUrl
            ));

            contextBuilder.AppendLine($"\n{match.Text}\n");
        }

        // 4. Construct Prompt using the Pack's Custom System Persona
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, $"""
                {pack.Manifest.SystemPrompt}

                --- AUTHORITATIVE GROUNDING CONTEXT ---
                {contextBuilder}
                """),
            new(ChatRole.User, request.Question)
        };

        // 5. In-Process Small Language Model Generation with Bounded Token Limits
        var chatOptions = new ChatOptions
        {
            MaxOutputTokens = 350,
            Temperature = 0.3f
        };

        var response = await _chatClient.GetResponseAsync(messages, chatOptions, cancellationToken: ct);

        return Ok(new AskResponse(response.Text, citations));
    }

    private static string? GetMetaString(IReadOnlyDictionary<string, object?> meta, string key)
    {
        if (!meta.TryGetValue(key, out var val) || val is null)
        {
            return null;
        }

        if (val is JsonElement element)
        {
            return element.ValueKind == JsonValueKind.String
                ? element.GetString()
                : element.ToString();
        }

        return val.ToString();
    }

    private static int GetMetaInt(IReadOnlyDictionary<string, object?> meta, string key, int defaultValue = 1)
    {
        if (!meta.TryGetValue(key, out var val) || val is null)
        {
            return defaultValue;
        }

        if (val is JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int num))
            {
                return num;
            }

            if (int.TryParse(element.GetString(), out int parsed))
            {
                return parsed;
            }

            return defaultValue;
        }

        if (val is int intVal)
        {
            return intVal;
        }

        if (val is long longVal)
        {
            return (int)longVal;
        }

        return int.TryParse(val.ToString(), out int fallback) ? fallback : defaultValue;
    }
}