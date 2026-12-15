[CmdletBinding()]
param([switch]$Detached)

$ErrorActionPreference = 'Stop'
$voiceBridgeRoot = $PSScriptRoot
$voiceBridgePython = Join-Path $voiceBridgeRoot '.venv\Scripts\python.exe'
$voiceBridgeEntry = Join-Path $voiceBridgeRoot 'serve.py'

if (-not (Test-Path -LiteralPath $voiceBridgePython)) {
    Push-Location -LiteralPath $voiceBridgeRoot
    try {
        uv sync --locked
        if ($LASTEXITCODE -ne 0) { throw 'uv sync failed.' }
    } finally {
        Pop-Location
    }
}

& $voiceBridgePython $voiceBridgeEntry --status
if ($LASTEXITCODE -eq 0 -or $LASTEXITCODE -eq 2) {
    if ($LASTEXITCODE -eq 2) { Write-Host 'VoiceBridge is already starting.' }
    exit 0
}

if (-not $Detached) {
    & $voiceBridgePython $voiceBridgeEntry
    exit $LASTEXITCODE
}

$voiceBridgePythonw = Join-Path $voiceBridgeRoot '.venv\Scripts\pythonw.exe'
if (-not (Test-Path -LiteralPath $voiceBridgePythonw)) {
    throw "Missing $voiceBridgePythonw"
}
$voiceBridgeCommand = '"{0}" "{1}" --log-file' -f $voiceBridgePythonw, $voiceBridgeEntry
$voiceBridgeLaunch = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
    CommandLine = $voiceBridgeCommand
    CurrentDirectory = $voiceBridgeRoot
}
if ($voiceBridgeLaunch.ReturnValue -ne 0) {
    throw "Win32_Process.Create failed with code $($voiceBridgeLaunch.ReturnValue)."
}

$voiceBridgeDeadline = [DateTime]::UtcNow.AddSeconds(15)
do {
    Start-Sleep -Milliseconds 300
    & $voiceBridgePython $voiceBridgeEntry --status
    if ($LASTEXITCODE -eq 0) { exit 0 }
} while ([DateTime]::UtcNow -lt $voiceBridgeDeadline)
throw "VoiceBridge did not answer /api/v1/ping. See $(Join-Path $voiceBridgeRoot 'logs\server.log')."
