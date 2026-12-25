using System.Net.Http.Json;
using DocuPack.Core.Licensing;
using DocuPack.Engine.Management;
using DocuPack.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Hosting;

namespace DocuPack.Web.Components.Pages;

public partial class Licenses : ComponentBase
{
    [Inject] private IWebHostEnvironment Env { get; set; } = default!;
    [Inject] private KnowledgePackManager PackManager { get; set; } = default!;
    [Inject] private OfflineLicenseVerifier? Verifier { get; set; }
    [Inject] private HttpClient Http { get; set; } = default!;

    private AppLicenseStatus? licenseInfo;
    private bool _hasKey;
    private bool _isKeyValid;
    private string? _statusDetail;
    private string? _errorMessage;
    private string? _successMessage;

    private List<string> _availablePackIds = [];
    private string _selectedPackId = string.Empty;
    private string? _packErrorMessage;
    private string? _packSuccessMessage;

    protected override async Task OnInitializedAsync()
    {
        RefreshStatus();
        LoadAvailablePacks();
        await LoadLicenseInfoAsync();
    }

    private async Task LoadLicenseInfoAsync()
    {
        try
        {
            licenseInfo = await Http.GetFromJsonAsync<AppLicenseStatus>("api/knowledge/license");
        }
        catch
        {
            licenseInfo = null;
        }
    }

    private void RefreshStatus()
    {
        string appKeyPath = Path.Combine(Env.ContentRootPath, "app.key");
        _hasKey = File.Exists(appKeyPath);

        if (!_hasKey)
        {
            _isKeyValid = false;
            _statusDetail = "Upload a valid .key file below to activate your license.";
            return;
        }

        string token = File.ReadAllText(appKeyPath).Trim();
        if (Verifier is null)
        {
            _isKeyValid = true;
            _statusDetail = "Key file present (verification disabled).";
            return;
        }

        var check = Verifier.VerifyApplicationLicense(token);
        _isKeyValid = check.IsValid;
        _statusDetail = check.IsValid
            ? "Signature verified and active."
            : $"Existing key failed verification: {check.FailureReason}";
    }

    private void LoadAvailablePacks()
    {
        string librariesRoot = Path.Combine(Env.ContentRootPath, "Libraries");
        if (!Directory.Exists(librariesRoot))
        {
            _availablePackIds = [];
            return;
        }

        _availablePackIds = Directory.GetDirectories(librariesRoot)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Cast<string>()
            .OrderBy(name => name)
            .ToList();

        if (_availablePackIds.Count > 0 && string.IsNullOrWhiteSpace(_selectedPackId))
        {
            _selectedPackId = _availablePackIds[0];
        }
    }

    private async Task HandleAppKeySelected(InputFileChangeEventArgs e)
    {
        _errorMessage = null;
        _successMessage = null;

        var file = e.File;
        if (!file.Name.EndsWith(".key", StringComparison.OrdinalIgnoreCase))
        {
            _errorMessage = "Please select a valid .key file (e.g., YourName.key).";
            return;
        }

        try
        {
            string token;
            using (var stream = file.OpenReadStream(maxAllowedSize: 64 * 1024))
            using (var reader = new StreamReader(stream))
            {
                token = (await reader.ReadToEndAsync()).Trim();
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                _errorMessage = "The selected key file is empty.";
                return;
            }

            if (Verifier is not null)
            {
                var check = Verifier.VerifyApplicationLicense(token);
                if (!check.IsValid)
                {
                    _errorMessage = $"Key rejected (existing app.key was NOT overwritten): {check.FailureReason}";
                    return;
                }
            }

            // Overwrite app.key in the application root
            string targetPath = Path.Combine(Env.ContentRootPath, "app.key");
            await File.WriteAllTextAsync(targetPath, token);

            // Re-scan packs so unlocked libraries activate immediately
            PackManager.DiscoverAndMountPacks(token);

            _successMessage = $"Uploaded '{file.Name}' and saved as app.key. All libraries refreshed.";
            RefreshStatus();
            await LoadLicenseInfoAsync();
        }
        catch (Exception ex)
        {
            _errorMessage = $"Failed to install key: {ex.Message}";
        }
    }

    private async Task HandlePackLicenseSelected(InputFileChangeEventArgs e)
    {
        _packErrorMessage = null;
        _packSuccessMessage = null;

        if (string.IsNullOrWhiteSpace(_selectedPackId))
        {
            _packErrorMessage = "Please select a target library pack.";
            return;
        }

        var file = e.File;
        if (!file.Name.EndsWith(".lic", StringComparison.OrdinalIgnoreCase))
        {
            _packErrorMessage = "Please select a valid .lic file.";
            return;
        }

        try
        {
            string token;
            using (var stream = file.OpenReadStream(maxAllowedSize: 64 * 1024))
            using (var reader = new StreamReader(stream))
            {
                token = (await reader.ReadToEndAsync()).Trim();
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                _packErrorMessage = "The selected license file is empty.";
                return;
            }

            if (Verifier is not null)
            {
                var check = Verifier.VerifyPackLicense(token, _selectedPackId);
                if (!check.IsValid)
                {
                    _packErrorMessage = $"License rejected (existing pack.lic was NOT overwritten): {check.FailureReason}";
                    return;
                }
            }

            string packDir = Path.Combine(Env.ContentRootPath, "Libraries", _selectedPackId);
            Directory.CreateDirectory(packDir);
            string targetPath = Path.Combine(packDir, "pack.lic");
            await File.WriteAllTextAsync(targetPath, token);

            string appKeyPath = Path.Combine(Env.ContentRootPath, "app.key");
            string? appKeyToken = File.Exists(appKeyPath)
                ? (await File.ReadAllTextAsync(appKeyPath)).Trim()
                : null;

            PackManager.DiscoverAndMountPacks(appKeyToken);

            _packSuccessMessage = $"Uploaded '{file.Name}' and saved as Libraries/{_selectedPackId}/pack.lic.";
        }
        catch (Exception ex)
        {
            _packErrorMessage = $"Failed to install pack license: {ex.Message}";
        }
    }
}