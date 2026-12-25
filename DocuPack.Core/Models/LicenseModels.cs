using System.Text.Json.Serialization;

namespace DocuPack.Core.Models;

public sealed class ApplicationLicensePayload
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "application";

    [JsonPropertyName("licensee")]
    public string Licensee { get; set; } = string.Empty;

    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;

    [JsonPropertyName("edition")]
    public string Edition { get; set; } = "Standard";

    [JsonPropertyName("issuedUtc")]
    public DateTime IssuedUtc { get; set; }

    [JsonPropertyName("expiresUtc")]
    public DateTime? ExpiresUtc { get; set; }

    [JsonPropertyName("hardwareLock")]
    public string? HardwareLock { get; set; }
}

public sealed class PackLicensePayload
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "docupack";

    [JsonPropertyName("packId")]
    public string PackId { get; set; } = string.Empty;

    [JsonPropertyName("licensee")]
    public string Licensee { get; set; } = string.Empty;

    [JsonPropertyName("issuedUtc")]
    public DateTime IssuedUtc { get; set; }

    [JsonPropertyName("expiresUtc")]
    public DateTime? ExpiresUtc { get; set; }
}

public sealed record LicenseVerificationResult(
    bool IsValid,
    string? FailureReason,
    object? Payload = null
);