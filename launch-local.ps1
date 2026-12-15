$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$serverScript = Join-Path $root 'server\start-server.ps1'
$clientExe = Join-Path $root 'dist\VoiceBridge-Portable\VoiceBridge.Client.exe'
$clientDir = Split-Path -Parent $clientExe

# 1. Ensure local VoiceBridge compute server is running (detached)
$serverUp = $false
try {
    $ping = Invoke-RestMethod -Uri 'http://127.0.0.1:18100/api/v1/ping' -TimeoutSec 2
    if ($ping.ok) { $serverUp = $true }
} catch {
    $serverUp = $false
}

if (-not $serverUp) {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File $serverScript -Detached | Out-Null
}

# 2. Launch VoiceBridge Windows desktop client (detached)
if (Test-Path $clientExe) {
    Start-Process -FilePath $clientExe -WorkingDirectory $clientDir
} else {
    throw "未找到客户端程序: $clientExe"
}
