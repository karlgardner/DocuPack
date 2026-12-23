<#
.SYNOPSIS
    Installs a DocuPack license key (app.key) into a deployed DocuPack folder.
    Automatically looks up InstallPath from the Windows Registry (HKCU then HKLM).
.PARAMETER KeyPath
    Path to the app.key file to install. Defaults to .\app.key next to this script.
.PARAMETER InstallDir
    Optional explicit target DocuPack deployment folder containing DocuPack.Web.exe.
#>
[CmdletBinding()]
param(
    [string]$KeyPath = (Join-Path $PSScriptRoot "app.key"),
    [string]$InstallDir = ""
)

$ErrorActionPreference = "Stop"

Write-Host "=== DocuPack License Key Installer ===" -ForegroundColor Cyan

# 1. Verify source key file exists and is non-empty
if (-not (Test-Path $KeyPath)) {
    Write-Host "ERROR: License key file not found at: $KeyPath" -ForegroundColor Red
    exit 1
}

$keyContent = (Get-Content -Path $KeyPath -Raw).Trim()
if ([string]::IsNullOrWhiteSpace($keyContent)) {
    Write-Host "ERROR: The key file '$KeyPath' is empty." -ForegroundColor Red
    exit 1
}

# 2. Look up InstallPath from Windows Registry if not explicitly provided
if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    foreach ($regPath in @("HKCU:\Software\DocuPack", "HKLM:\Software\DocuPack")) {
        if (Test-Path $regPath) {
            $regValue = (Get-ItemProperty -Path $regPath -Name "InstallPath" -ErrorAction SilentlyContinue).InstallPath
            if (-not [string]::IsNullOrWhiteSpace($regValue) -and (Test-Path $regValue)) {
                $InstallDir = $regValue
                Write-Host "Found DocuPack install via registry ($regPath): $InstallDir" -ForegroundColor DarkGray
                break
            }
        }
    }
}

# 3. Fallback if registry key wasn't found
if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    if (Test-Path (Join-Path (Get-Location) "DocuPack.Web.exe")) {
        $InstallDir = (Get-Location).Path
    } else {
        Write-Host "Registry entry HKCU/HKLM:\Software\DocuPack\InstallPath not found." -ForegroundColor Yellow
        $InstallDir = Read-Host "Enter the path to your DocuPack folder (containing DocuPack.Web.exe)"
    }
}

$InstallDir = $InstallDir.Trim('"').Trim()

if (-not (Test-Path $InstallDir)) {
    Write-Host "ERROR: Target folder does not exist: $InstallDir" -ForegroundColor Red
    exit 1
}

$exePath = Join-Path $InstallDir "DocuPack.Web.exe"
$pubKeyPath = Join-Path $InstallDir "public_key.pem"

if (-not (Test-Path $exePath)) {
    Write-Host "WARNING: DocuPack.Web.exe was not found in '$InstallDir'." -ForegroundColor Yellow
    $confirm = Read-Host "Continue installing app.key here anyway? (y/N)"
    if ($confirm -ne "y" -and $confirm -ne "Y") {
        Write-Host "Installation cancelled." -ForegroundColor Yellow
        exit 0
    }
}

if (-not (Test-Path $pubKeyPath)) {
    Write-Host "WARNING: public_key.pem was not found in '$InstallDir'. Key verification may fail." -ForegroundColor Yellow
}

# 4. Backup existing app.key if present
$destKeyPath = Join-Path $InstallDir "app.key"
if (Test-Path $destKeyPath) {
    $backupPath = Join-Path $InstallDir "app.key.bak"
    Copy-Item -Path $destKeyPath -Destination $backupPath -Force
    Write-Host "Backed up previous key to: $backupPath" -ForegroundColor DarkGray
}

# 5. Copy the new key into place
Copy-Item -Path $KeyPath -Destination $destKeyPath -Force
Write-Host ""
Write-Host "SUCCESS: Installed license key to $destKeyPath" -ForegroundColor Green
Write-Host "Please restart DocuPack (DocuPack.Web.exe) to activate the license." -ForegroundColor Cyan