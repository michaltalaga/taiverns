# Runs tAIverns locally. First run: installs npm dependencies and writes server/api/.dev.vars with a fresh admin key.
# Then `wrangler dev` builds the dashboard and serves it with the API at http://localhost:8787. Ctrl+C stops it.
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

# `npm ci`, not `npm install`: install exactly follows package-lock.json, whose optional platform packages a plain
# install prunes on whatever platform it runs on (https://github.com/npm/cli/issues/4828), breaking rolldown.
if (-not (Test-Path "node_modules")) {
    npm ci
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$devVars = "server/api/.dev.vars"
if (-not (Test-Path $devVars)) {
    Set-Content $devVars "ADMIN_KEY=dev-$([guid]::NewGuid().ToString('N'))"
}

$adminKey = (Get-Content $devVars | Where-Object { $_ -match "^ADMIN_KEY=" }) -replace "^ADMIN_KEY=", ""
Write-Host "Dashboard and API: http://localhost:8787 - sign in with admin key: $adminKey"

npm run dev
