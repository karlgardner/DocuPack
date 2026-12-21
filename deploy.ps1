<#
.SYNOPSIS
    Stops the NewsScraper background task, publishes a fresh Release build to
    C:\Apps\NewsScraper, restarts the task silently, and verifies it is live.
.EXAMPLE
    .\deploy.ps1
    .\deploy.ps1 -PreserveLiveSitesJson
#>


param(
    [string]$DeployDir = "C:\Apps\NewsScraper",
    [string]$TaskName = "NewsScraper",
    [string]$HealthUrl = "http://localhost:5085",
    [switch]$PreserveLiveSitesJson
)

.\sync-repo.ps1

# Self-elevate if not already running as Administrator
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)

if (-not $isAdmin) {
    $shellExe = (Get-Process -Id $PID).Path
    $argList = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$PSCommandPath`"")
    $argList += @("-DeployDir", "`"$DeployDir`"", "-TaskName", "`"$TaskName`"", "-HealthUrl", "`"$HealthUrl`"")
    if ($PreserveLiveSitesJson) { $argList += "-PreserveLiveSitesJson" }

    Write-Host "Requesting Administrator elevation..." -ForegroundColor Yellow
    Start-Process -FilePath $shellExe -Verb RunAs -ArgumentList $argList -Wait
    exit
}

$ErrorActionPreference = "Stop"

try {
    $ProjectFile = Join-Path $PSScriptRoot "NewsScraper.csproj"
    $LocalSitesJson = Join-Path $PSScriptRoot "sites.json"
    $LiveSitesJson = Join-Path $DeployDir "sites.json"

    if (-not (Test-Path $ProjectFile)) {
        throw "Could not find NewsScraper.csproj in $PSScriptRoot"
    }

    Write-Host "`n[1/4] Stopping $TaskName background task..." -ForegroundColor Cyan
    $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    if ($null -ne $task) {
        Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    }

    Get-Process -Name "NewsScraper" -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq (Join-Path $DeployDir "NewsScraper.exe") } |
        Stop-Process -Force -ErrorAction SilentlyContinue

    Start-Sleep -Seconds 1

    Write-Host "[2/4] Publishing Release build to $DeployDir..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Path $DeployDir -Force | Out-Null

    $backupSites = $null
    if ($PreserveLiveSitesJson -and (Test-Path $LiveSitesJson)) {
        $backupSites = Get-Content $LiveSitesJson -Raw
    }

    dotnet publish $ProjectFile -c Release -o $DeployDir
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed."
    }

    if ($null -ne $backupSites) {
        Set-Content -Path $LiveSitesJson -Value $backupSites -Encoding UTF8
        Write-Host "      Preserved existing live sites.json." -ForegroundColor DarkGray
    }
    elseif (Test-Path $LocalSitesJson) {
        Copy-Item $LocalSitesJson $LiveSitesJson -Force
        Write-Host "      Copied project sites.json to $DeployDir." -ForegroundColor DarkGray
    }

    Write-Host "[3/4] Starting $TaskName background task..." -ForegroundColor Cyan
    if ($null -eq $task) {
        throw "Scheduled task '$TaskName' does not exist. Register it first."
    }
    Start-ScheduledTask -TaskName $TaskName

    Write-Host "[4/4] Verifying $HealthUrl..." -ForegroundColor Cyan
    $healthy = $false
    for ($i = 1; $i -le 10; $i++) {
        Start-Sleep -Seconds 1
        try {
            $resp = Invoke-WebRequest -Uri $HealthUrl -UseBasicParsing -TimeoutSec 3
            if ($resp.StatusCode -eq 200) {
                $healthy = $true
                break
            }
        }
        catch {
            # Still starting up
        }
    }

    if ($healthy) {
        Write-Host "`n[SUCCESS] NewsScraper deployed and responding (HTTP 200) at $HealthUrl" -ForegroundColor Green
    }
    else {
        Write-Warning "Task started, but $HealthUrl did not return HTTP 200 within 10 seconds."
    }
}
catch {
    Write-Host "`n[ERROR] $_" -ForegroundColor Red
}
finally {
    Write-Host "`nPress Enter to close..." -ForegroundColor DarkGray
    Read-Host | Out-Null
}