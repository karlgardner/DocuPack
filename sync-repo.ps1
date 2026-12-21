$ErrorActionPreference = "Stop"
$ProjectName = Split-Path -Leaf $PSScriptRoot
$ExcludeFile = Join-Path $PSScriptRoot ".rclone-exclude.txt"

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
appsettings.Production.json
.env
**/Libraries/**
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