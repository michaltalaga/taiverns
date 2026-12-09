# Runs tAIverns locally. First run: installs npm dependencies. Then `wrangler dev` builds the dashboard and serves it
# with the API at http://localhost:8787, where whoever sets a fresh server up is its first admin. Ctrl+C stops it.
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

# `npm ci`, not `npm install`: install exactly follows package-lock.json, whose optional platform packages a plain
# install prunes on whatever platform it runs on (https://github.com/npm/cli/issues/4828), breaking rolldown.
if (-not (Test-Path "node_modules")) {
    npm ci
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "Dashboard and API: http://localhost:8787 - on a fresh server, set it up there to be its first admin"

npm run dev
