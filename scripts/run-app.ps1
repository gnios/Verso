$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$appProject = Join-Path $repoRoot 'src/Verso.App'
$appExecutable = [IO.Path]::GetFullPath((Join-Path $appProject 'bin/Debug/net10.0/Verso.App.exe'))

& (Join-Path $PSScriptRoot 'build-ui.ps1')

foreach ($app in (Get-Process -Name Verso.App -ErrorAction SilentlyContinue | Where-Object Path -eq $appExecutable)) {
    if (-not $app.CloseMainWindow() -or -not $app.WaitForExit(5000)) {
        throw 'Feche a janela do Verso deste workspace antes de executar o script novamente.'
    }
}

dotnet build $appProject --configuration Debug
if ($LASTEXITCODE -ne 0) { throw 'Falha ao compilar o Verso.' }

Start-Process -FilePath $appExecutable -WorkingDirectory (Split-Path -Parent $appExecutable)
