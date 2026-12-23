using DocuPack.Core.Branding;
using DocuPack.Core.Models;
using System.Security.Cryptography;
using System.Text.Json;

TerminalBrand.Initialize(
    appName: "DocuPack - Offline License Key Generator",
    version: "1.0.0",
    subtitle: "In-Process AI Document Library Engine"
);

TerminalBrand.LogStatus("ENGINE", "Loading ONNX Runtime and SQLite Vector Store...", ConsoleColor.Cyan);

while (true)
{
    Console.WriteLine("1. Generate New ECDSA Key Pair (private_key.pem & public_key.pem)");
    Console.WriteLine("2. Sign Application Key (Standard or Pro <Name>.key)");
    Console.WriteLine("3. Sign DocuPack Library Key (pack.lic)");
    Console.WriteLine("4. Exit");
    Console.Write("\nSelect option (1-4): ");

    var choice = Console.ReadLine()?.Trim();

    switch (choice)
    {
        case "1":
            GenerateKeyPair();
            break;
        case "2":
            SignApplicationKey();
            break;
        case "3":
            SignPackKey();
            break;
        case "4":
            return;
        default:
            Console.WriteLine("Invalid selection.\n");
            break;
    }

    Console.WriteLine("\n--------------------------------------------\n");
}

static void GenerateKeyPair()
{
    using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    string privatePem = ecdsa.ExportECPrivateKeyPem();
    string publicPem = ecdsa.ExportSubjectPublicKeyInfoPem();

    File.WriteAllText("private_key.pem", privatePem);
    File.WriteAllText("public_key.pem", publicPem);

    Console.WriteLine("\n[SUCCESS] Key pair generated and saved:");
    Console.WriteLine(" - private_key.pem (KEEP SECURE - NEVER DISTRIBUTE)");
    Console.WriteLine(" - public_key.pem  (Embed into DocuPack.Web root)");
}

static void SignApplicationKey()
{
    if (!File.Exists("private_key.pem"))
    {
        Console.WriteLine("\n[ERROR] private_key.pem not found. Generate keys first (Option 1).");
        return;
    }

    Console.Write("\nEnter Licensee Name (e.g. Karl Gardner): ");
    string name = Console.ReadLine()?.Trim() ?? "User";
    if (string.IsNullOrWhiteSpace(name)) name = "User";

    Console.Write("Enter Email: ");
    string email = Console.ReadLine()?.Trim() ?? "user@example.com";

    Console.WriteLine("\nSelect License Edition:");
    Console.WriteLine(" 1. Pro (Unlocks custom library creation & auto-unlocks all packs)");
    Console.WriteLine(" 2. Commercial");
    Console.WriteLine(" 3. Standard (Pre-packaged libraries only)");
    Console.Write("Choice (1-3, default 1): ");
    var edChoice = Console.ReadLine()?.Trim();
    string edition = edChoice switch
    {
        "2" => "Commercial",
        "3" => "Standard",
        _ => "Pro"
    };

    Console.Write("Hardware Lock ID (Leave blank for unrestricted): ");
    string? hw = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(hw)) hw = null;

    var payload = new ApplicationLicensePayload
    {
        Type = "application",
        Licensee = name,
        Email = email,
        Edition = edition,
        IssuedUtc = DateTime.UtcNow,
        ExpiresUtc = null, // Perpetual offline license
        HardwareLock = hw
    };

    string token = SignPayload(payload);
    string safeName = SanitizeFileName(name);
    string fileName = $"{safeName}.key";
    File.WriteAllText(fileName, token);

    Console.WriteLine($"\n[SUCCESS] Generated {edition} key '{fileName}':");
    Console.WriteLine(token);
    Console.WriteLine($"\n-> Upload '{fileName}' via the /licenses Key Management page (it will be saved as app.key).");
}

static void SignPackKey()
{
    if (!File.Exists("private_key.pem"))
    {
        Console.WriteLine("\n[ERROR] private_key.pem not found. Generate keys first (Option 1).");
        return;
    }

    Console.Write("\nEnter Pack ID (e.g. survival, autorepair): ");
    string packId = Console.ReadLine()?.Trim() ?? "survival";

    Console.Write("Enter Licensee Name: ");
    string name = Console.ReadLine()?.Trim() ?? "User";

    var payload = new PackLicensePayload
    {
        Type = "docupack",
        PackId = packId,
        Licensee = name,
        IssuedUtc = DateTime.UtcNow,
        ExpiresUtc = null
    };

    string token = SignPayload(payload);
    File.WriteAllText($"{packId}.lic", token);

    Console.WriteLine($"\n[SUCCESS] Generated {packId}.lic:");
    Console.WriteLine(token);
}

static string SanitizeFileName(string name)
{
    var invalidChars = Path.GetInvalidFileNameChars();
    var cleaned = new string(name
        .Where(c => !char.IsWhiteSpace(c) && !invalidChars.Contains(c))
        .ToArray());

    return string.IsNullOrWhiteSpace(cleaned) ? "User" : cleaned;
}

static string SignPayload<T>(T payload)
{
    string privatePem = File.ReadAllText("private_key.pem");
    using var ecdsa = ECDsa.Create();
    ecdsa.ImportFromPem(privatePem);

    byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
    byte[] signatureBytes = ecdsa.SignData(payloadBytes, HashAlgorithmName.SHA256);

    string payloadBase64 = Convert.ToBase64String(payloadBytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    string signatureBase64 = Convert.ToBase64String(signatureBytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    return $"{payloadBase64}.{signatureBase64}";
}