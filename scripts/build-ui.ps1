$ErrorActionPreference = 'Stop'
$uiPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'ui'
$npm = if ($env:OS -eq 'Windows_NT') { 'npm.cmd' } else { 'npm' }

if (-not (Test-Path -LiteralPath (Join-Path $uiPath 'node_modules/vite/package.json'))) {
    & $npm --prefix $uiPath ci
    if ($LASTEXITCODE -ne 0) { throw 'Falha ao instalar as dependencias do frontend.' }
}

& $npm --prefix $uiPath run build
if ($LASTEXITCODE -ne 0) { throw 'Falha ao compilar o frontend.' }
