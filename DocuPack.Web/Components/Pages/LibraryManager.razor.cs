using System.Net.Http.Headers;
using System.Net.Http.Json;
using DocuPack.Core.Models;
using DocuPack.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace DocuPack.Web.Components.Pages;

public partial class LibraryManager : ComponentBase
{
    [Inject] private HttpClient Http { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    private List<PackSummary> availablePacks = [];
    private string selectedPackId = "";
    private List<DocumentItemSummary> documents = [];
    private AppLicenseStatus? licenseInfo;
    private string searchQuery = "";
    private int currentPage = 1;
    private const int PageSize = 15;

    private bool isUploading = false;
    private bool isImporting = false;
    private bool isExporting = false;
    private int exportPercent = 0;
    private int exportProcessedFiles = 0;
    private int exportTotalFiles = 0;
    private string exportCurrentFile = "";

    private bool showCreateModal = false;
    private bool showImportModal = false;
    private bool showEditModal = false;
    private bool showHelpModal = false;
    private string statusMessage = "";
    private bool isError = false;

    private CreatePackRequest newPack = new();
    private UpdatePackManifestRequest editPack = new();

    private sealed class ExportStartResponse
    {
        public string JobId { get; set; } = "";
    }

    private sealed class ExportStatusResponse
    {
        public string State { get; set; } = "";
        public int ProcessedFiles { get; set; }
        public int TotalFiles { get; set; }
        public int Percent { get; set; }
        public string CurrentFile { get; set; } = "";
        public string? Error { get; set; }
    }

    private IReadOnlyList<DocumentItemSummary> FilteredDocuments =>
        string.IsNullOrWhiteSpace(searchQuery)
            ? documents
            : documents.Where(d => d.FileName.Contains(searchQuery, StringComparison.OrdinalIgnoreCase)).ToList();

    private IReadOnlyList<DocumentItemSummary> PagedDocuments =>
        FilteredDocuments.Skip((currentPage - 1) * PageSize).Take(PageSize).ToList();

    private int TotalPages => Math.Max(1, (int)Math.Ceiling(FilteredDocuments.Count / (double)PageSize));

    protected override async Task OnInitializedAsync()
    {
        try
        {
            licenseInfo = await Http.GetFromJsonAsync<AppLicenseStatus>("api/knowledge/license");
        }
        catch { }

        await LoadPacks();
    }

    private void HandleGlobalKeyDown(KeyboardEventArgs e)
    {
        if (e.Key == "Escape" && showHelpModal)
        {
            showHelpModal = false;
        }
    }

    private async Task LoadPacks()
    {
        availablePacks = await Http.GetFromJsonAsync<List<PackSummary>>("api/knowledge/packs") ?? [];
        if (availablePacks.Count > 0 && string.IsNullOrWhiteSpace(selectedPackId))
        {
            selectedPackId = availablePacks[0].Id;
        }
        await LoadDocuments();
    }

    private async Task LoadDocuments()
    {
        if (string.IsNullOrWhiteSpace(selectedPackId))
        {
            documents = [];
            return;
        }

        documents = await Http.GetFromJsonAsync<List<DocumentItemSummary>>($"api/management/{selectedPackId}/documents") ?? [];
        currentPage = 1;
    }

    private async Task OpenEditModal()
    {
        if (string.IsNullOrWhiteSpace(selectedPackId)) return;

        try
        {
            var manifest = await Http.GetFromJsonAsync<PackManifest>($"api/management/{selectedPackId}/manifest");
            if (manifest is not null)
            {
                editPack = new UpdatePackManifestRequest
                {
                    DisplayName = manifest.DisplayName,
                    Description = manifest.Description,
                    SystemPrompt = manifest.SystemPrompt,
                    SampleQueriesCsv = string.Join(", ", manifest.SampleQueries)
                };
                showEditModal = true;
            }
        }
        catch (Exception ex)
        {
            statusMessage = $"Failed to load manifest: {ex.Message}";
            isError = true;
        }
    }

    private async Task SavePackManifestAsync()
    {
        if (string.IsNullOrWhiteSpace(selectedPackId)) return;

        if (string.IsNullOrWhiteSpace(editPack.DisplayName) || string.IsNullOrWhiteSpace(editPack.SystemPrompt))
        {
            statusMessage = "Display Name and System Persona are required.";
            isError = true;
            return;
        }

        try
        {
            var res = await Http.PutAsJsonAsync($"api/management/{selectedPackId}/manifest", editPack);
            var result = await res.Content.ReadFromJsonAsync<PackOperationResult>();

            if (res.IsSuccessStatusCode && result?.Success == true)
            {
                showEditModal = false;
                statusMessage = result.Message;
                isError = false;
                await LoadPacks();
            }
            else
            {
                statusMessage = result?.Message ?? "Failed to save pack.json.";
                isError = true;
            }
        }
        catch (Exception ex)
        {
            statusMessage = $"Save error: {ex.Message}";
            isError = true;
        }
    }

    private async Task StartExportAsync()
    {
        if (string.IsNullOrWhiteSpace(selectedPackId) || isExporting) return;

        isExporting = true;
        exportPercent = 0;
        exportProcessedFiles = 0;
        exportTotalFiles = 0;
        exportCurrentFile = "Starting export...";
        statusMessage = "";
        isError = false;
        StateHasChanged();

        try
        {
            var startRes = await Http.PostAsync($"api/management/{selectedPackId}/export/start", null);
            if (!startRes.IsSuccessStatusCode)
            {
                statusMessage = await startRes.Content.ReadAsStringAsync();
                isError = true;
                return;
            }

            var started = await startRes.Content.ReadFromJsonAsync<ExportStartResponse>();
            if (string.IsNullOrWhiteSpace(started?.JobId))
            {
                statusMessage = "Failed to start export job.";
                isError = true;
                return;
            }

            while (true)
            {
                await Task.Delay(500);
                var status = await Http.GetFromJsonAsync<ExportStatusResponse>($"api/management/export/status/{started.JobId}");
                if (status is null)
                {
                    statusMessage = "Lost track of export job.";
                    isError = true;
                    return;
                }

                exportPercent = status.Percent;
                exportProcessedFiles = status.ProcessedFiles;
                exportTotalFiles = status.TotalFiles;
                exportCurrentFile = status.CurrentFile;
                StateHasChanged();

                if (status.State == "ready")
                {
                    await JS.InvokeVoidAsync("eval", $"window.location.href = 'api/management/export/download/{started.JobId}'");
                    statusMessage = $"Export complete ({exportTotalFiles} files). Download started.";
                    isError = false;
                    break;
                }

                if (status.State == "failed")
                {
                    statusMessage = $"Export failed: {status.Error}";
                    isError = true;
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            statusMessage = $"Export error: {ex.Message}";
            isError = true;
        }
        finally
        {
            isExporting = false;
            StateHasChanged();
        }
    }

    private async Task HandleFileUpload(InputFileChangeEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(selectedPackId)) return;

        isUploading = true;
        statusMessage = "";
        isError = false;

        try
        {
            foreach (var file in e.GetMultipleFiles(20))
            {
                using var content = new MultipartFormDataContent();
                var fileContent = new StreamContent(file.OpenReadStream(maxAllowedSize: 250_000_000));
                fileContent.Headers.ContentType = new MediaTypeHeaderValue(file.ContentType);
                content.Add(fileContent, "file", file.Name);

                var res = await Http.PostAsync($"api/management/{selectedPackId}/upload", content);
                if (!res.IsSuccessStatusCode)
                {
                    var err = await res.Content.ReadFromJsonAsync<PackOperationResult>();
                    statusMessage = err?.Message ?? $"Failed to upload '{file.Name}'.";
                    isError = true;
                    break;
                }
            }

            if (!isError)
            {
                statusMessage = "Upload and indexing completed successfully!";
            }
        }
        catch (Exception ex)
        {
            statusMessage = $"Upload error: {ex.Message}";
            isError = true;
        }
        finally
        {
            isUploading = false;
            await LoadDocuments();
        }
    }

    private async Task DeleteDoc(string fileName)
    {
        bool confirmed = await JS.InvokeAsync<bool>("confirm", $"Are you sure you want to delete '{fileName}'? This will permanently purge its text chunks and vectors.");
        if (!confirmed) return;

        var res = await Http.DeleteAsync($"api/management/{selectedPackId}/docs/{Uri.EscapeDataString(fileName)}");
        if (res.IsSuccessStatusCode)
        {
            statusMessage = $"'{fileName}' was deleted and vectors pruned.";
            isError = false;
            await LoadDocuments();
        }
        else
        {
            statusMessage = $"Failed to delete '{fileName}'.";
            isError = true;
        }
    }

    private async Task DeleteCurrentLibrary()
    {
        if (string.IsNullOrWhiteSpace(selectedPackId)) return;

        bool confirmed = await JS.InvokeAsync<bool>("confirm",
            $"DANGER: Are you sure you want to permanently delete the '{selectedPackId}' library and all of its files and vector databases? This cannot be undone.");

        if (!confirmed) return;

        var res = await Http.DeleteAsync($"api/management/packs/{selectedPackId}");
        var result = await res.Content.ReadFromJsonAsync<PackOperationResult>();

        if (res.IsSuccessStatusCode && result?.Success == true)
        {
            statusMessage = result.Message;
            isError = false;
            selectedPackId = "";
            await LoadPacks();
        }
        else
        {
            statusMessage = result?.Message ?? "Failed to delete library.";
            isError = true;
        }
    }

    private async Task HandlePackImport(InputFileChangeEventArgs e)
    {
        var file = e.File;
        if (file is null) return;

        isImporting = true;
        statusMessage = "";
        isError = false;

        try
        {
            using var content = new MultipartFormDataContent();
            var fileContent = new StreamContent(file.OpenReadStream(maxAllowedSize: 5_368_709_120)); // 5 GB max bundle
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Add(fileContent, "file", file.Name);

            var res = await Http.PostAsync("api/management/import", content);
            var result = await res.Content.ReadFromJsonAsync<PackOperationResult>();

            if (res.IsSuccessStatusCode && result?.Success == true)
            {
                showImportModal = false;
                statusMessage = result.Message;
                isError = false;
                selectedPackId = result.PackId ?? "";
                await LoadPacks();
            }
            else
            {
                statusMessage = result?.Message ?? "Failed to import knowledge pack.";
                isError = true;
            }
        }
        catch (Exception ex)
        {
            statusMessage = $"Import error: {ex.Message}";
            isError = true;
        }
        finally
        {
            isImporting = false;
        }
    }

    private async Task CreatePackAsync()
    {
        if (string.IsNullOrWhiteSpace(newPack.DisplayName) || string.IsNullOrWhiteSpace(newPack.Id))
        {
            statusMessage = "Display Name and ID are required.";
            isError = true;
            return;
        }

        var res = await Http.PostAsJsonAsync("api/management/packs/create", newPack);
        var result = await res.Content.ReadFromJsonAsync<PackOperationResult>();

        if (res.IsSuccessStatusCode && result?.Success == true)
        {
            showCreateModal = false;
            statusMessage = result.Message;
            isError = false;
            selectedPackId = result.PackId ?? newPack.Id;
            newPack = new();
            await LoadPacks();
        }
        else
        {
            statusMessage = result?.Message ?? "Failed to create knowledge pack.";
            isError = true;
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024 * 1024 * 1024)
            return $"{(bytes / 1024f / 1024f / 1024f):N2} GB";
        if (bytes >= 1024 * 1024)
            return $"{(bytes / 1024f / 1024f):N1} MB";
        return $"{(bytes / 1024f):N0} KB";
    }
}