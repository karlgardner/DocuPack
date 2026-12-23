[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$KeyFile,

    [Parameter(Mandatory = $true)]
    [string]$CustomerName,

    [string]$OutputDir = ".\dist-keys"
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path $KeyFile)) {
    throw "Key file not found: $KeyFile"
}

$safeName = ($CustomerName -replace '[^a-zA-Z0-9_-]', '_')
$stagingDir = Join-Path $env:TEMP "dp_keypkg_$safeName"
if (Test-Path $stagingDir) { Remove-Item $stagingDir -Recurse -Force }
New-Item -ItemType Directory -Path $stagingDir | Out-Null

Copy-Item $KeyFile (Join-Path $stagingDir "app.key") -Force
Copy-Item (Join-Path $PSScriptRoot "Install-DocuPackKey.ps1") (Join-Path $stagingDir "Install-DocuPackKey.ps1") -Force

if (-not (Test-Path $OutputDir)) { New-Item -ItemType Directory -Path $OutputDir | Out-Null }
$zipPath = Join-Path $OutputDir "DocuPack-Key-$safeName.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

Compress-Archive -Path "$stagingDir\*" -DestinationPath $zipPath
Remove-Item $stagingDir -Recurse -Force

Write-Host "Packaged key bundle: $zipPath" -ForegroundColor Green