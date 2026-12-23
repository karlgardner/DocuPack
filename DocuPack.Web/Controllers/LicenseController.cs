using DocuPack.Core.Licensing;
using DocuPack.Engine.Management;
using Microsoft.AspNetCore.Mvc;

namespace DocuPack.Web.Controllers;

[ApiController]
[Route("api/licenses")]
public sealed class LicenseController : ControllerBase
{
    private readonly IWebHostEnvironment _env;
    private readonly KnowledgePackManager _packManager;
    private readonly OfflineLicenseVerifier? _verifier;

    public LicenseController(
        IWebHostEnvironment env,
        KnowledgePackManager packManager,
        OfflineLicenseVerifier? verifier = null)
    {
        _env = env;
        _packManager = packManager;
        _verifier = verifier;
    }

    [HttpGet("status")]
    public IActionResult GetStatus()
    {
        string appKeyPath = Path.Combine(_env.ContentRootPath, "app.key");
        bool exists = System.IO.File.Exists(appKeyPath);

        if (!exists)
        {
            return Ok(new
            {
                installed = false,
                isValid = false,
                message = "No app.key found."
            });
        }

        string token = System.IO.File.ReadAllText(appKeyPath).Trim();
        var result = _verifier?.VerifyApplicationLicense(token);

        return Ok(new
        {
            installed = true,
            isValid = result?.IsValid ?? true,
            message = result?.IsValid == false ? result.FailureReason : "Active"
        });
    }

    [HttpPost("upload-app-key")]
    [RequestSizeLimit(1024 * 64)] // 64 KB cap — key tokens are small
    public async Task<IActionResult> UploadAppKey([FromForm] IFormFile? file)
    {
        if (file is null || file.Length == 0)
        {
            return BadRequest(new { error = "No key file provided." });
        }

        string ext = Path.GetExtension(file.FileName);
        if (!string.Equals(ext, ".key", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { error = "Please upload a .key file (e.g., KarlGardner.key)." });
        }

        string token;
        using (var reader = new StreamReader(file.OpenReadStream()))
        {
            token = (await reader.ReadToEndAsync()).Trim();
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return BadRequest(new { error = "The uploaded key file is empty." });
        }

        // Validate BEFORE overwriting an existing app.key
        if (_verifier is not null)
        {
            var check = _verifier.VerifyApplicationLicense(token);
            if (!check.IsValid)
            {
                return BadRequest(new { error = $"Invalid key: {check.FailureReason}" });
            }
        }

        // Always save to app root as app.key, overwriting any existing file
        string targetPath = Path.Combine(_env.ContentRootPath, "app.key");
        await System.IO.File.WriteAllTextAsync(targetPath, token);

        // Immediately refresh pack lock states so no restart is required
        _packManager.DiscoverAndMountPacks(token);

        return Ok(new
        {
            message = $"Installed '{file.FileName}' as app.key and refreshed all library packs.",
            savedTo = "app.key"
        });
    }

    [HttpPost("upload-pack-license")]
    [RequestSizeLimit(1024 * 64)]
    public async Task<IActionResult> UploadPackLicense([FromForm] string packId, [FromForm] IFormFile? file)
    {
        if (string.IsNullOrWhiteSpace(packId))
        {
            return BadRequest(new { error = "A target Pack ID is required." });
        }

        if (file is null || file.Length == 0)
        {
            return BadRequest(new { error = "No license file provided." });
        }

        string ext = Path.GetExtension(file.FileName);
        if (!string.Equals(ext, ".lic", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { error = "Please upload a .lic file." });
        }

        string packDir = Path.Combine(_env.ContentRootPath, "Libraries", packId);
        if (!Directory.Exists(packDir))
        {
            return NotFound(new { error = $"Library folder for pack '{packId}' was not found." });
        }

        string token;
        using (var reader = new StreamReader(file.OpenReadStream()))
        {
            token = (await reader.ReadToEndAsync()).Trim();
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return BadRequest(new { error = "The uploaded license file is empty." });
        }

        if (_verifier is not null)
        {
            var check = _verifier.VerifyPackLicense(token, packId);
            if (!check.IsValid)
            {
                return BadRequest(new { error = $"Invalid pack license: {check.FailureReason}" });
            }
        }

        string targetPath = Path.Combine(packDir, "pack.lic");
        await System.IO.File.WriteAllTextAsync(targetPath, token);

        string appKeyPath = Path.Combine(_env.ContentRootPath, "app.key");
        string? appKeyToken = System.IO.File.Exists(appKeyPath)
            ? (await System.IO.File.ReadAllTextAsync(appKeyPath)).Trim()
            : null;

        _packManager.DiscoverAndMountPacks(appKeyToken);

        return Ok(new
        {
            message = $"Installed '{file.FileName}' as Libraries/{packId}/pack.lic.",
            savedTo = $"Libraries/{packId}/pack.lic"
        });
    }
}