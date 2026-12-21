$ErrorActionPreference = "Stop"
$ProjectName = Split-Path -Leaf $PSScriptRoot
$ExcludeFile = Join-Path $PSScriptRoot ".rclone-exclude.txt"

# Ensure Windows maps code extensions to text/plain so rclone doesn't upload them as application/octet-stream
foreach ($ext in @(".razor", ".cs", ".csproj", ".slnx", ".json", ".ps1", ".md")) {
    $regPath = "HKCU:\Software\Classes\$ext"
    if (-not (Test-Path $regPath)) {
        New-Item -Path $regPath -Force | Out-Null
    }
    $currentType = (Get-ItemProperty -Path $regPath -Name "Content Type" -ErrorAction SilentlyContinue)."Content Type"
    if (-not $currentType -or $currentType -eq "application/octet-stream") {
        Set-ItemProperty -Path $regPath -Name "Content Type" -Value "text/plain"
    }
}

if (-not (Test-Path $ExcludeFile)) {
@"
bin/
obj/
publish/
.publish/
.vs/
.git/
*.user
*.suo
*.db
*.db-wal
*.db-shm
*.dll
*.pdb
*.onnx
*.onnx.data
appsettings.Production.json
.env
**/Libraries/**
**/Models/**
chat_history.db
chat_history.db-shm
chat_history.db-wal
"@ | Set-Content -Path $ExcludeFile -Encoding UTF8
}

rclone sync $PSScriptRoot "gdrive:$ProjectName" `
    --exclude-from $ExcludeFile `
    --transfers 8 `
    --checkers 16 `
    --tpslimit 10 `
    --tpslimit-burst 10 `
    --drive-pacer-min-sleep 10ms `
    --drive-chunk-size 64M `
    --fast-list `
    --retries 5 `
    --low-level-retries 10 `
    --stats-one-line -v