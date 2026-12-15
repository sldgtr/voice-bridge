[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$voiceBridgePython = Join-Path $PSScriptRoot '.venv\Scripts\python.exe'
if (-not (Test-Path -LiteralPath $voiceBridgePython)) {
    Write-Host 'VoiceBridge environment has not been created.'
    exit 0
}

& $voiceBridgePython (Join-Path $PSScriptRoot 'serve.py') --stop
exit $LASTEXITCODE
