using DocuPack.Core.Branding;
using DocuPack.Core.Extractors;
using DocuPack.Core.Licensing;
using DocuPack.Core.Models;
using DocuPack.Core.Services;
using DocuPack.Engine.Embeddings;
using DocuPack.Engine.Inference;
using DocuPack.Engine.Management;
using DocuPack.Engine.Storage;
using DocuPack.Web.Components;
using DocuPack.Web.Services;
using Microsoft.Extensions.AI;

TerminalBrand.Initialize(
    appName: "DocuPack - Server",
    version: "1.0.0",
    subtitle: "In-Process AI Document Library Engine"
);

TerminalBrand.LogStatus("ENGINE", "Loading ONNX Runtime and SQLite Vector Store...", ConsoleColor.Cyan);

var builder = WebApplication.CreateBuilder(args);

// 1. Add Controllers and Modern Blazor Web App Services
builder.Services.AddControllers();
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Register HttpClient with the server's base address for Blazor components
builder.Services.AddScoped(sp =>
{
    var navigationManager = sp.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
    return new HttpClient
    {
        BaseAddress = new Uri(navigationManager.BaseUri),
        Timeout = TimeSpan.FromMinutes(5) // Allow local in-process AI generation to complete without timing out
    };
});

// 2. Register Document Extractors for Ingestion
builder.Services.AddSingleton<IDocumentExtractor, PdfDocumentExtractor>();
builder.Services.AddSingleton<IDocumentExtractor, DocxDocumentExtractor>();
builder.Services.AddSingleton<IDocumentExtractor, DocDocumentExtractor>();
builder.Services.AddSingleton<IDocumentExtractor, TextDocumentExtractor>();
builder.Services.AddSingleton<KnowledgePackSyncService>();

// 3. Register Conversation History Store (for streaming & multi-round chats)
string chatDbPath = Path.Combine(builder.Environment.ContentRootPath, "chat_history.db");
builder.Services.AddSingleton(new SqliteConversationStore(chatDbPath));

// 4. Setup Offline License Verifier (Optional public key)
string publicPemPath = Path.Combine(builder.Environment.ContentRootPath, "public_key.pem");
OfflineLicenseVerifier? licenseVerifier = null;
if (File.Exists(publicPemPath))
{
    licenseVerifier = new OfflineLicenseVerifier(File.ReadAllText(publicPemPath));
    builder.Services.AddSingleton(licenseVerifier);
}

// 5. Configure Knowledge Pack Manager (Scans /Libraries directory)
string librariesPath = Path.Combine(builder.Environment.ContentRootPath, "Libraries");
var packManager = new KnowledgePackManager(librariesPath, licenseVerifier);

// Check for root application license (app.key)
string appKeyPath = Path.Combine(builder.Environment.ContentRootPath, "app.key");
string? appKeyToken = File.Exists(appKeyPath) ? File.ReadAllText(appKeyPath).Trim() : null;

// Mount all packs; if app.key is Pro/Commercial, all libraries are automatically unlocked without pack.lic
packManager.DiscoverAndMountPacks(appKeyToken);
builder.Services.AddSingleton(packManager);

// 6. Register In-Process ONNX Embedding Model
string embeddingModelDir = Path.Combine(builder.Environment.ContentRootPath, "models", "embeddings");
string embeddingModelPath = Path.Combine(embeddingModelDir, "model.onnx");
string vocabPath = Path.Combine(embeddingModelDir, "vocab.txt");
OnnxEmbeddingGenerator? embedder = null;

if (File.Exists(embeddingModelPath) && File.Exists(vocabPath))
{
    embedder = new OnnxEmbeddingGenerator(embeddingModelPath, vocabPath);
    builder.Services.AddSingleton(embedder);
}
else
{
    Console.WriteLine("[WARN] Embedding model weights missing from models/embeddings/");
}

// 7. Register Dynamic AI Provider (Local In-Process Phi-3.5-mini INT4 or OpenAI for Pro/Commercial)
string slmModelDir = Path.Combine(builder.Environment.ContentRootPath, "models", "phi-3.5-mini-onnx");
IChatClient? inProcessChatClient = null;

if (Directory.Exists(slmModelDir))
{
    inProcessChatClient = new OnnxChatClient(slmModelDir);
}
else
{
    Console.WriteLine("[WARN] SLM ONNX model directory missing from models/phi-3.5-mini-onnx/");
}

builder.Services.AddSingleton<IChatClient>(_ =>
    new DynamicChatClient(
        inProcessClient: inProcessChatClient,
        licenseVerifier: licenseVerifier,
        contentRootPath: builder.Environment.ContentRootPath));

var app = builder.Build();

// =========================================================================
// STARTUP INDEXING PIPELINE
// Runs incremental sync over all discovered packs before opening Kestrel
// =========================================================================
if (embedder is not null)
{
    var syncService = app.Services.GetRequiredService<KnowledgePackSyncService>();
    var packs = packManager.GetAvailablePacks();

    Console.WriteLine("\n========================================================");
    Console.WriteLine($"Starting DocuPack Startup Sync ({packs.Count} pack(s) detected)...");
    Console.WriteLine("========================================================");

    foreach (var pack in packs)
    {
        // 1. Calculate fast directory fingerprint
        string currentFingerprint = KnowledgePackSyncService.ComputeLibraryFingerprint(pack.PackDirectory);
        string? savedFingerprint = await pack.VectorStore.GetMetadataAsync("library_fingerprint");

        // 2. If nothing changed, skip immediately!
        if (!string.IsNullOrEmpty(currentFingerprint) && currentFingerprint == savedFingerprint)
        {
            Console.WriteLine($"[LIBRARY UP TO DATE]: {pack.Manifest.DisplayName} ({pack.Manifest.Id}) - No changes detected.");
            continue;
        }

        Console.WriteLine($"\n[SYNCING PACK]: {pack.Manifest.DisplayName} ({pack.Manifest.Id})");

        var progress = new Progress<SyncProgress>(p =>
        {
            Console.WriteLine($"  [{p.CurrentIndex}/{p.TotalFiles}] {p.CurrentFile} -> {p.Status}");
        });

        var report = await syncService.SyncPackAsync(
            pack.PackDirectory,
            getExistingRecordsAsync: async () => await pack.VectorStore.GetIndexedDocumentsAsync(),
            deleteDocumentChunksAsync: async file => await pack.VectorStore.DeleteDocumentChunksAsync(file),
            persistChunksAsync: async chunks =>
            {
                var texts = chunks.Select(c => c.Text).ToList();
                var generatedEmbeddings = await embedder.GenerateAsync(texts);

                var itemsToInsert = chunks
                    .Zip(generatedEmbeddings, (chunk, emb) => (chunk, emb.Vector))
                    .ToList();

                await pack.VectorStore.UpsertChunksBatchAsync(itemsToInsert);
            },
            recordIndexedDocumentAsync: async doc => await pack.VectorStore.RecordIndexedDocumentAsync(doc),
            reclaimSpaceAsync: async () => await pack.VectorStore.ReclaimDiskSpaceAsync(),
            progress: progress,
            cancellationToken: CancellationToken.None
        );

        // 3. Save the new fingerprint once sync completes
        await pack.VectorStore.SetMetadataAsync("library_fingerprint", currentFingerprint);

        Console.WriteLine($"[PACK COMPLETED]: Added: {report.AddedCount}, Updated: {report.UpdatedCount}, Skipped: {report.SkippedCount}, Deleted: {report.DeletedCount} in {report.Elapsed.TotalSeconds:N1}s");
    }

    Console.WriteLine("========================================================\n");
}
else
{
    Console.WriteLine("[SKIP] Startup indexing skipped: Embedding model not loaded.");
}

// =========================================================================
// HTTP PIPELINE & ROUTING
// =========================================================================
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseAntiforgery();

app.MapControllers();

// Modern .NET 10 Blazor Web App Component Routing
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();