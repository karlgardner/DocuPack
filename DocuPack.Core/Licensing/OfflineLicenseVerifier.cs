using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocuPack.Core.Models;

namespace DocuPack.Core.Licensing;

public sealed class OfflineLicenseVerifier
{
    private readonly ECDsa _publicEcdsa;

    public OfflineLicenseVerifier(string publicKeyPem)
    {
        _publicEcdsa = ECDsa.Create();
        _publicEcdsa.ImportFromPem(publicKeyPem);
    }

    public LicenseVerificationResult VerifyApplicationLicense(string rawToken, string? currentHardwareId = null)
    {
        var result = VerifyTokenPayload<ApplicationLicensePayload>(rawToken);
        if (!result.IsValid || result.Payload is not ApplicationLicensePayload payload)
        {
            return result;
        }

        if (!payload.Type.Equals("application", StringComparison.OrdinalIgnoreCase))
        {
            return new LicenseVerificationResult(false, "Invalid token type: expected application license.");
        }

        if (payload.ExpiresUtc.HasValue && payload.ExpiresUtc.Value < DateTime.UtcNow)
        {
            return new LicenseVerificationResult(false, "Application license has expired.");
        }

        if (!string.IsNullOrWhiteSpace(payload.HardwareLock) &&
            !string.IsNullOrWhiteSpace(currentHardwareId) &&
            !payload.HardwareLock.Equals(currentHardwareId, StringComparison.OrdinalIgnoreCase))
        {
            return new LicenseVerificationResult(false, "License is locked to different hardware.");
        }

        return new LicenseVerificationResult(true, null, payload);
    }

    public LicenseVerificationResult VerifyPackLicense(string rawToken, string expectedPackId)
    {
        var result = VerifyTokenPayload<PackLicensePayload>(rawToken);
        if (!result.IsValid || result.Payload is not PackLicensePayload payload)
        {
            return result;
        }

        if (!payload.Type.Equals("docupack", StringComparison.OrdinalIgnoreCase))
        {
            return new LicenseVerificationResult(false, "Invalid token type: expected docupack license.");
        }

        if (!payload.PackId.Equals(expectedPackId, StringComparison.OrdinalIgnoreCase))
        {
            return new LicenseVerificationResult(false, $"License pack mismatch: issued for '{payload.PackId}', but expected '{expectedPackId}'.");
        }

        if (payload.ExpiresUtc.HasValue && payload.ExpiresUtc.Value < DateTime.UtcNow)
        {
            return new LicenseVerificationResult(false, "DocuPack license has expired.");
        }

        return new LicenseVerificationResult(true, null, payload);
    }

    private LicenseVerificationResult VerifyTokenPayload<T>(string rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return new LicenseVerificationResult(false, "License token is empty.");
        }

        var parts = rawToken.Trim().Split('.');
        if (parts.Length != 2)
        {
            return new LicenseVerificationResult(false, "Malformed license token format.");
        }

        try
        {
            byte[] payloadBytes = Convert.FromBase64String(PadBase64(parts[0]));
            byte[] signatureBytes = Convert.FromBase64String(PadBase64(parts[1]));

            bool isSignatureValid = _publicEcdsa.VerifyData(
                payloadBytes,
                signatureBytes,
                HashAlgorithmName.SHA256);

            if (!isSignatureValid)
            {
                return new LicenseVerificationResult(false, "Cryptographic signature verification failed.");
            }

            var payload = JsonSerializer.Deserialize<T>(payloadBytes);
            if (payload is null)
            {
                return new LicenseVerificationResult(false, "Failed to parse license payload JSON.");
            }

            return new LicenseVerificationResult(true, null, payload);
        }
        catch (Exception ex)
        {
            return new LicenseVerificationResult(false, $"License validation error: {ex.Message}");
        }
    }

    public bool IsProOrCommercial(string? appToken, string? currentHardwareId = null)
    {
        if (string.IsNullOrWhiteSpace(appToken))
            return false;

        var result = VerifyApplicationLicense(appToken, currentHardwareId);
        if (!result.IsValid || result.Payload is not ApplicationLicensePayload appPayload)
            return false;

        return appPayload.Edition.Equals("Pro", StringComparison.OrdinalIgnoreCase) ||
               appPayload.Edition.Equals("Commercial", StringComparison.OrdinalIgnoreCase);
    }

    private static string PadBase64(string input)
    {
        string padded = input.Replace('-', '+').Replace('_', '/');
        return (padded.Length % 4) switch
        {
            2 => padded + "==",
            3 => padded + "=",
            _ => padded
        };
    }
}