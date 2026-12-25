using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocuPack.Core.Models;
using DocuPack.Engine.Embeddings;
using DocuPack.Engine.Management;
using DocuPack.Engine.Storage;
using DocuPack.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.AI;
using Microsoft.JSInterop;

namespace DocuPack.Web.Components.Pages;

public partial class Index : ComponentBase
{
    [Inject] private KnowledgePackManager PackManager { get; set; } = default!;
    [Inject] private OnnxEmbeddingGenerator Embedder { get; set; } = default!;
    [Inject] private IChatClient ChatClient { get; set; } = default!;
    [Inject] private SqliteConversationStore ConversationStore { get; set; } = default!;
    [Inject] private HttpClient Http { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private IWebHostEnvironment Env { get; set; } = default!;

    private ElementReference promptInputRef;
    private List<PackSummary> availablePacks = [];
    private string selectedPackId = "";
    private PackSummary? activePack;
    private AppLicenseStatus? licenseInfo;

    // Active AI Provider Status
    private bool isUsingOpenAi = false;
    private string activeProviderLabel = "Local In-Process Engine";

    // Sidebar Collapse State (starts collapsed)
    private bool isSidebarOpen = false;

    // Help Modal State
    private bool showHelpModal = false;

    // Multi-turn and Session State
    private List<ConversationSession> sessions = [];
    private string activeSessionId = "";
    private List<ConversationMessage> currentMessages = [];

    // Prompt & Streaming State
    private string userQuestion = "";
    private bool isSubmitting = false;
    private bool isStreaming = false;
    private string streamingText = "";
    private List<SourceCitation> liveCitations = [];
    private CancellationTokenSource? generationCts;
    private string? copiedMessageId;

    // @ Mention Autocomplete State
    private List<string> packFileNames = [];
    private bool showMentionDropdown = false;
    private List<string> filteredMentionFiles = [];
    private int mentionSelectedIndex = 0;
    private int mentionStartIndex = -1;

    // Strictly requires quotes around each target file name: @"filename" or @'filename'
    private static readonly Regex QuotedFileMentionRegex = new("@[\"'\"']([^\"']+)[\"']", RegexOptions.Compiled);

    private List<string> draftTargetFiles => ExtractQuotedFileMentions(userQuestion).TargetFiles;

    private bool IsFileInActivePack(string fileName) =>
        packFileNames.Any(f => string.Equals(f, fileName, StringComparison.OrdinalIgnoreCase));

    protected override async Task OnInitializedAsync()
    {
        try { licenseInfo = await Http.GetFromJsonAsync<AppLicenseStatus>("api/knowledge/license"); } catch { }

        RefreshActiveProviderStatus();

        try
        {
            availablePacks = await Http.GetFromJsonAsync<List<PackSummary>>("api/knowledge/packs") ?? [];
            if (availablePacks.Count > 0)
            {
                selectedPackId = availablePacks[0].Id;
                activePack = availablePacks[0];
                await LoadSessionsForPack(selectedPackId);
                await LoadPackFileNamesAsync(selectedPackId);
            }
        }
        catch { }
    }

    private void RefreshActiveProviderStatus()
    {
        isUsingOpenAi = false;
        activeProviderLabel = "Local In-Process Engine";

        bool isPro = licenseInfo?.IsProOrCommercial ?? false;
        if (!isPro) return;

        string settingsPath = Path.Combine(Env.ContentRootPath, "ai-provider.json");
        if (!File.Exists(settingsPath)) return;

        try
        {
            string json = File.ReadAllText(settingsPath);
            var settings = JsonSerializer.Deserialize<AiProviderSettings>(json);
            if (settings is not null &&
                string.Equals(settings.ActiveProvider, "OpenAI", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(settings.OpenAiApiKey))
            {
                isUsingOpenAi = true;
                string model = string.IsNullOrWhiteSpace(settings.OpenAiModel) ? "gpt-4o-mini" : settings.OpenAiModel.Trim();
                activeProviderLabel = $"OpenAI ({model})";
            }
        }
        catch { }
    }

    private void ToggleSidebar() => isSidebarOpen = !isSidebarOpen;

    private void CloseSidebar() => isSidebarOpen = false;

    private async Task HandleGlobalKeyDown(KeyboardEventArgs e)
    {
        if (e.AltKey && e.Key.Equals("s", StringComparison.OrdinalIgnoreCase))
        {
            ToggleSidebar();
            return;
        }

        if (e.AltKey && e.Key.Equals("k", StringComparison.OrdinalIgnoreCase))
        {
            try { await promptInputRef.FocusAsync(); } catch { }
            return;
        }

        if (e.AltKey && e.Key.Equals("n", StringComparison.OrdinalIgnoreCase))
        {
            StartNewConversation();
            return;
        }

        if (e.Key == "Escape")
        {
            if (showHelpModal)
            {
                showHelpModal = false;
            }
            else if (showMentionDropdown)
            {
                CloseMentionDropdown();
            }
            else if (isStreaming)
            {
                StopGeneration();
            }
        }
    }

    private async Task CopyMessageAsync(string messageId, string content)
    {
        try
        {
            await JS.InvokeVoidAsync("navigator.clipboard.writeText", content);
            copiedMessageId = messageId;
            StateHasChanged();

            await Task.Delay(1800);
            if (copiedMessageId == messageId)
            {
                copiedMessageId = null;
                StateHasChanged();
            }
        }
        catch { }
    }

    private async Task OnPackSelected()
    {
        activePack = availablePacks.FirstOrDefault(p => p.Id == selectedPackId);
        await LoadSessionsForPack(selectedPackId);
        await LoadPackFileNamesAsync(selectedPackId);
    }

    private async Task LoadPackFileNamesAsync(string packId)
    {
        packFileNames = [];
        CloseMentionDropdown();

        var pack = PackManager.GetPack(packId);
        if (pack is null) return;

        try
        {
            var docs = await pack.VectorStore.GetIndexedDocumentsAsync();
            packFileNames = docs.Keys
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch { }
    }

    private void OnQuestionInput(ChangeEventArgs e)
    {
        userQuestion = e.Value?.ToString() ?? string.Empty;

        int atIndex = userQuestion.LastIndexOf('@');
        if (atIndex < 0)
        {
            CloseMentionDropdown();
            return;
        }

        string afterAt = userQuestion[(atIndex + 1)..];

        if (afterAt.StartsWith("\"") || afterAt.StartsWith("'"))
        {
            CloseMentionDropdown();
            return;
        }

        if (atIndex > 0 && !char.IsWhiteSpace(userQuestion[atIndex - 1]))
        {
            CloseMentionDropdown();
            return;
        }

        mentionStartIndex = atIndex;
        string filter = afterAt.Trim();

        filteredMentionFiles = string.IsNullOrEmpty(filter)
            ? packFileNames.Take(20).ToList()
            : packFileNames
                .Where(f => f.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .Take(20)
                .ToList();

        showMentionDropdown = filteredMentionFiles.Count > 0;
        mentionSelectedIndex = 0;
    }

    private void SelectMentionFile(string fileName)
    {
        if (mentionStartIndex < 0 || mentionStartIndex > userQuestion.Length)
        {
            CloseMentionDropdown();
            return;
        }

        string prefix = userQuestion[..mentionStartIndex];
        userQuestion = $"{prefix}@\"{fileName}\" ";
        CloseMentionDropdown();
    }

    private void RemoveDraftScope(string targetFile)
    {
        var matches = QuotedFileMentionRegex.Matches(userQuestion);
        for (int i = matches.Count - 1; i >= 0; i--)
        {
            if (string.Equals(matches[i].Groups[1].Value.Trim(), targetFile, StringComparison.OrdinalIgnoreCase))
            {
                userQuestion = userQuestion.Remove(matches[i].Index, matches[i].Length);
                break;
            }
        }
        userQuestion = Regex.Replace(userQuestion, @"\s{2,}", " ").TrimStart();
        CloseMentionDropdown();
    }

    private void CloseMentionDropdown()
    {
        showMentionDropdown = false;
        filteredMentionFiles = [];
        mentionSelectedIndex = 0;
        mentionStartIndex = -1;
    }

    private void ClearQuestion()
    {
        userQuestion = string.Empty;
        CloseMentionDropdown();
    }

    private void StopGeneration()
    {
        try
        {
            generationCts?.Cancel();
        }
        catch { }
    }

    private async Task LoadSessionsForPack(string packId)
    {
        sessions = await ConversationStore.GetSessionsAsync(packId);
        if (sessions.Count > 0)
        {
            await SelectSession(sessions[0].Id);
        }
        else
        {
            StartNewConversation();
        }
    }

    private void StartNewConversation()
    {
        activeSessionId = Guid.NewGuid().ToString("N");
        currentMessages = [];
        streamingText = "";
        liveCitations = [];
        isSidebarOpen = false;
    }

    private async Task SelectSession(string sessionId)
    {
        activeSessionId = sessionId;
        currentMessages = await ConversationStore.GetMessagesAsync(sessionId);
        streamingText = "";
        liveCitations = [];
        isSidebarOpen = false;
    }

    private async Task DeleteSession(string sessionId)
    {
        await ConversationStore.DeleteSessionAsync(sessionId);
        sessions = await ConversationStore.GetSessionsAsync(selectedPackId);
        if (activeSessionId == sessionId)
        {
            if (sessions.Count > 0) await SelectSession(sessions[0].Id);
            else StartNewConversation();
        }
    }

    private async Task RunSampleQuery(string sample)
    {
        userQuestion = sample;
        CloseMentionDropdown();
        await SubmitQuestion();
    }

    private async Task HandleKeyDown(KeyboardEventArgs e)
    {
        if (showMentionDropdown && filteredMentionFiles.Count > 0)
        {
            if (e.Key == "ArrowDown")
            {
                mentionSelectedIndex = (mentionSelectedIndex + 1) % filteredMentionFiles.Count;
                return;
            }
            if (e.Key == "ArrowUp")
            {
                mentionSelectedIndex = (mentionSelectedIndex - 1 + filteredMentionFiles.Count) % filteredMentionFiles.Count;
                return;
            }
            if (e.Key == "Enter" || e.Key == "Tab")
            {
                SelectMentionFile(filteredMentionFiles[mentionSelectedIndex]);
                return;
            }
            if (e.Key == "Escape")
            {
                CloseMentionDropdown();
                return;
            }
        }

        if (e.Key == "Enter" && !isSubmitting && !isStreaming && !string.IsNullOrWhiteSpace(userQuestion))
        {
            await SubmitQuestion();
        }
    }

    private static (List<string> TargetFiles, string CleanedQuestion) ExtractQuotedFileMentions(string question)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            return ([], question);
        }

        var matches = QuotedFileMentionRegex.Matches(question);
        if (matches.Count == 0)
        {
            return ([], question);
        }

        var files = new List<string>();
        var cleaned = question;

        for (int i = matches.Count - 1; i >= 0; i--)
        {
            var m = matches[i];
            string file = m.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(file) && !files.Contains(file, StringComparer.OrdinalIgnoreCase))
            {
                files.Insert(0, file);
            }
            cleaned = cleaned.Remove(m.Index, m.Length);
        }

        cleaned = Regex.Replace(cleaned, @"\s{2,}", " ").Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            cleaned = files.Count > 1
                ? "Compare the key information across these documents."
                : "Summarize the key information in this document.";
        }

        return (files, cleaned);
    }

    private async Task SubmitQuestion()
    {
        if (isSubmitting || isStreaming) return;
        if (string.IsNullOrWhiteSpace(userQuestion) || activePack is null || !activePack.IsLicensed) return;

        isSubmitting = true;
        CloseMentionDropdown();

        string question = userQuestion.Trim();
        userQuestion = string.Empty;

        var tempUserMsg = new ConversationMessage(
            Id: Guid.NewGuid().ToString("N"),
            SessionId: activeSessionId,
            Role: "user",
            Content: question,
            CitationsJson: null,
            CreatedAtUtc: DateTime.UtcNow
        );
        currentMessages.Add(tempUserMsg);

        isStreaming = true;
        streamingText = "";
        liveCitations = [];

        generationCts?.Dispose();
        generationCts = new CancellationTokenSource();
        var ct = generationCts.Token;

        StateHasChanged();
        await Task.Yield();

        List<SourceCitation> citations = [];
        bool wasCanceled = false;

        try
        {
            var pack = PackManager.GetPack(activePack.Id);
            if (pack is null) return;

            if (!sessions.Any(s => s.Id == activeSessionId))
            {
                string title = question.Length > 36 ? $"{question[..33]}..." : question;
                var session = new ConversationSession(activeSessionId, activePack.Id, title, DateTime.UtcNow, DateTime.UtcNow);
                await ConversationStore.CreateSessionAsync(session);
                sessions.Insert(0, session);
            }

            await ConversationStore.AppendMessageAsync(tempUserMsg);

            var (targetFiles, effectiveQuestion) = ExtractQuotedFileMentions(question);

            var queryEmbeddings = await Embedder.GenerateAsync([effectiveQuestion]);
            var queryVector = queryEmbeddings.First().Vector;

            var combinedMatches = new List<SearchResult>();

            if (targetFiles.Count > 0)
            {
                int perFileTopK = targetFiles.Count == 1 ? 6 : 4;
                foreach (var targetFile in targetFiles)
                {
                    var fileMatches = await pack.VectorStore.SearchByDocumentFileAsync(
                        targetFile,
                        queryVector,
                        topK: perFileTopK);
                    combinedMatches.AddRange(fileMatches);
                }

                if (combinedMatches.Count == 0)
                {
                    var fallback = await pack.VectorStore.HybridSearchAsync(
                        queryVector,
                        effectiveQuestion,
                        topK: pack.Manifest.RagSettings.TopK,
                        minRelevance: pack.Manifest.RagSettings.MinRelevance,
                        useHybrid: pack.Manifest.RagSettings.UseHybrid);
                    combinedMatches.AddRange(fallback);
                }
            }
            else
            {
                var hybridMatches = await pack.VectorStore.HybridSearchAsync(
                    queryVector,
                    question,
                    topK: pack.Manifest.RagSettings.TopK,
                    minRelevance: pack.Manifest.RagSettings.MinRelevance,
                    useHybrid: pack.Manifest.RagSettings.UseHybrid);
                combinedMatches.AddRange(hybridMatches);
            }

            var contextBuilder = new StringBuilder();

            foreach (var match in combinedMatches)
            {
                var meta = match.Metadata;
                string title = meta.TryGetValue("title", out var t) ? t?.ToString() ?? "Document" : "Document";
                string file = meta.TryGetValue("file", out var f) ? f?.ToString() ?? "" : "";
                string ext = meta.TryGetValue("ext", out var e) ? e?.ToString() ?? ".pdf" : ".pdf";
                int locIndex = meta.TryGetValue("locationIndex", out var li) && int.TryParse(li?.ToString(), out int val) ? val : 1;
                string locLabel = meta.TryGetValue("locationLabel", out var ll) ? ll?.ToString() ?? $"Page {locIndex}" : $"Page {locIndex}";

                string actionUrl = ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                    ? $"/api/documents/{pack.Manifest.Id}/{Uri.EscapeDataString(file)}#page={locIndex}"
                    : $"/api/documents/{pack.Manifest.Id}/{Uri.EscapeDataString(file)}";

                citations.Add(new SourceCitation(title, file, ext, locIndex, locLabel, match.Text, match.Similarity, actionUrl));

                contextBuilder.AppendLine($"""
                --- BEGIN DOCUMENT: "{file}" ({title}) | {locLabel} ---
                {match.Text}
                --- END DOCUMENT ---

                """);
            }

            liveCitations = citations;
            StateHasChanged();

            string systemDirective;
            if (targetFiles.Count == 0)
            {
                systemDirective = pack.Manifest.SystemPrompt;
            }
            else if (targetFiles.Count == 1)
            {
                systemDirective = $"""
                {pack.Manifest.SystemPrompt}

                CRITICAL DIRECTIVE:
                The user has explicitly scoped this inquiry to document "{targetFiles[0]}".
                All excerpts provided below under AUTHORITATIVE GROUNDING CONTEXT are the direct contents of this document.
                NEVER state that you cannot access files or documents. Answer the question using the provided text directly.
                """;
            }
            else
            {
                string fileList = string.Join(", ", targetFiles.Select(f => $"\"{f}\""));
                systemDirective = $"""
                {pack.Manifest.SystemPrompt}

                CRITICAL DIRECTIVE:
                The user has explicitly scoped this inquiry to multiple documents: {fileList}.
                All excerpts provided below under AUTHORITATIVE GROUNDING CONTEXT are the direct contents of these documents, labeled by filename.
                Compare or synthesize across them side-by-side clearly referencing each document name.
                NEVER state that you cannot access files or documents. Answer using the provided text directly.
                """;
            }

            var chatHistory = new List<ChatMessage>
            {
                new(ChatRole.System, $"""
                {systemDirective}

                --- AUTHORITATIVE GROUNDING CONTEXT ---
                {contextBuilder}
                """)
            };

            var recentTurns = currentMessages.TakeLast(6);
            foreach (var turn in recentTurns)
            {
                chatHistory.Add(new ChatMessage(
                    turn.Role.Equals("user", StringComparison.OrdinalIgnoreCase) ? ChatRole.User : ChatRole.Assistant,
                    turn.Content));
            }

            var chatOptions = new ChatOptions { MaxOutputTokens = 1024, Temperature = 0.3f };
            var stream = ChatClient.GetStreamingResponseAsync(chatHistory, chatOptions, ct);

            int consecutiveBlankCount = 0;

            await foreach (var update in stream.WithCancellation(ct))
            {
                if (string.IsNullOrEmpty(update.Text))
                    continue;

                if (update.Text.Contains("<|end|>") ||
                    update.Text.Contains("<|endoftext|>") ||
                    update.Text.Contains("<|user|>"))
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(update.Text))
                {
                    if (streamingText.Length > 0)
                    {
                        consecutiveBlankCount++;
                        if (consecutiveBlankCount > 2)
                        {
                            break;
                        }
                    }
                }
                else
                {
                    consecutiveBlankCount = 0;
                }

                streamingText += update.Text;
                StateHasChanged();
            }
        }
        catch (OperationCanceledException)
        {
            wasCanceled = true;
        }
        catch (Exception ex)
        {
            streamingText = $"Error generating response: {ex.Message}";
        }
        finally
        {
            if (wasCanceled)
            {
                streamingText = string.IsNullOrWhiteSpace(streamingText)
                    ? "(Generation stopped.)"
                    : $"{streamingText.TrimEnd()}\n\n(Generation stopped.)";
            }
            else
            {
                streamingText = streamingText.TrimEnd();
            }

            if (!string.IsNullOrWhiteSpace(streamingText))
            {
                string citationsJson = JsonSerializer.Serialize(citations);
                var assistantMsg = new ConversationMessage(
                    Id: Guid.NewGuid().ToString("N"),
                    SessionId: activeSessionId,
                    Role: "assistant",
                    Content: streamingText,
                    CitationsJson: citationsJson,
                    CreatedAtUtc: DateTime.UtcNow
                );
                currentMessages.Add(assistantMsg);
                try { await ConversationStore.AppendMessageAsync(assistantMsg); } catch { }
            }

            generationCts?.Dispose();
            generationCts = null;
            isStreaming = false;
            isSubmitting = false;
            streamingText = "";
            liveCitations = [];
            StateHasChanged();
        }
    }

    // Lightweight, HTML-safe offline Markdown renderer
    private static string RenderMarkdownToHtml(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return string.Empty;

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder();
        bool inCodeBlock = false;
        bool inUl = false;
        bool inOl = false;

        void CloseLists()
        {
            if (inUl) { sb.Append("</ul>"); inUl = false; }
            if (inOl) { sb.Append("</ol>"); inOl = false; }
        }

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();

            if (trimmed.StartsWith("```"))
            {
                CloseLists();
                if (!inCodeBlock)
                {
                    sb.Append("<pre><code>");
                    inCodeBlock = true;
                }
                else
                {
                    sb.Append("</code></pre>");
                    inCodeBlock = false;
                }
                continue;
            }

            if (inCodeBlock)
            {
                sb.AppendLine(WebUtility.HtmlEncode(rawLine));
                continue;
            }

            if (string.IsNullOrWhiteSpace(trimmed))
            {
                CloseLists();
                continue;
            }

            if (trimmed.StartsWith("### "))
            {
                CloseLists();
                sb.Append($"<h3>{FormatInlineMarkdown(trimmed[4..])}</h3>");
            }
            else if (trimmed.StartsWith("## "))
            {
                CloseLists();
                sb.Append($"<h2>{FormatInlineMarkdown(trimmed[3..])}</h2>");
            }
            else if (trimmed.StartsWith("# "))
            {
                CloseLists();
                sb.Append($"<h1>{FormatInlineMarkdown(trimmed[2..])}</h1>");
            }
            else if (trimmed.StartsWith("> "))
            {
                CloseLists();
                sb.Append($"<blockquote>{FormatInlineMarkdown(trimmed[2..])}</blockquote>");
            }
            else if (trimmed.StartsWith("- ") || trimmed.StartsWith("* "))
            {
                if (inOl) { sb.Append("</ol>"); inOl = false; }
                if (!inUl) { sb.Append("<ul>"); inUl = true; }
                sb.Append($"<li>{FormatInlineMarkdown(trimmed[2..])}</li>");
            }
            else if (Regex.IsMatch(trimmed, @"^\d+\.\s+"))
            {
                if (inUl) { sb.Append("</ul>"); inUl = false; }
                if (!inOl) { sb.Append("<ol>"); inOl = true; }
                var content = Regex.Replace(trimmed, @"^\d+\.\s+", "");
                sb.Append($"<li>{FormatInlineMarkdown(content)}</li>");
            }
            else
            {
                CloseLists();
                sb.Append($"<p>{FormatInlineMarkdown(trimmed)}</p>");
            }
        }

        CloseLists();
        if (inCodeBlock) sb.Append("</code></pre>");

        return sb.ToString();
    }

    private static string FormatInlineMarkdown(string text)
    {
        var encoded = WebUtility.HtmlEncode(text);
        encoded = Regex.Replace(encoded, @"`([^`]+)`", "<code>$1</code>");
        encoded = Regex.Replace(encoded, @"\*\*([^*]+)\*\*", "<strong>$1</strong>");
        encoded = Regex.Replace(encoded, @"(?<!\*)\*([^*]+)\*(?!\*)", "<em>$1</em>");
        return encoded;
    }

    private static List<SourceCitation> ParseCitations(string json)
    {
        try { return JsonSerializer.Deserialize<List<SourceCitation>>(json) ?? []; }
        catch { return []; }
    }

    private static string GetMatchClass(float score) => score switch
    {
        >= 0.70f => "dp-match-high",
        >= 0.45f => "dp-match-med",
        _ => "dp-match-low"
    };
}