[CmdletBinding()]
param(
    [string]$OutputPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$projectRoot = Split-Path -Parent $PSScriptRoot
if (-not $OutputPath) { $OutputPath = Join-Path $projectRoot 'dist\VoiceBridge-Portable' }
$projectFile = Join-Path $PSScriptRoot 'VoiceBridge.Client.csproj'
$uiSource = Join-Path $projectRoot 'ui'
$output = [IO.Path]::GetFullPath($OutputPath)
foreach ($source in @($PSScriptRoot, $uiSource)) {
    $sourceFull = [IO.Path]::GetFullPath($source).TrimEnd('\')
    $outputFull = $output.TrimEnd('\')
    if ($outputFull.Equals($sourceFull, [StringComparison]::OrdinalIgnoreCase) -or
        $outputFull.StartsWith($sourceFull + '\', [StringComparison]::OrdinalIgnoreCase) -or
        $sourceFull.StartsWith($outputFull + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Output must be separate from source files: $output"
    }
}
foreach ($file in @('index.html', 'overlay.html')) {
    if (-not (Test-Path -LiteralPath (Join-Path $uiSource $file) -PathType Leaf)) {
        throw "Required UI asset is missing: $file"
    }
}
# A failed publish leaves any existing package usable.
$parent = Split-Path -Parent $output
New-Item -ItemType Directory -Path $parent -Force | Out-Null
$staging = Join-Path $parent ('.voicebridge-publish-' + [Guid]::NewGuid().ToString('N'))
& dotnet publish $projectFile -c Release -r win-x64 --self-contained true -o $staging
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed (exit $LASTEXITCODE). Output: $staging"
}
Copy-Item -LiteralPath $uiSource -Destination (Join-Path $staging 'ui') -Recurse
@"
VoiceBridge Windows 便携客户端

1. 将整个 VoiceBridge-Portable 目录复制到另一台 Windows x64 电脑。放在可写目录，
   启动 VoiceBridge.Client.exe。已内置 .NET 6，系统需要 Microsoft Edge WebView2 Runtime。
   Microsoft Evergreen Runtime 下载：https://developer.microsoft.com/microsoft-edge/webview2/#download-section
2. 打开「远程连接」，粘贴在算力电脑上生成的 vb1:// 连接码。局域网应能访问算力电脑的
   18100 端口。通过公网连接时，请使用算力服务配置的 wss:// 地址。连接码含 Token。
3. 选择你的实体麦克风和耳机。需要把译音送入微信、Discord 或 Zoom 时，从 https://vb-audio.com/Cable/ 下载并安装 VB-CABLE，按安装程序提示完成后刷新设备。VoiceBridge 的发声输出选
   CABLE Input，通话软件的麦克风选 CABLE Output。用试音核对发声和监听输出。
4. 在监听通道勾选正在使用的软件。按进程捕获需要 Windows build 20348 或更新版本；
   较旧系统可使用整机扬声器环回。打开总开关开始同传。
5. Ctrl+Alt+M 切换麦克风同传，Ctrl+Alt+L 切换酷狗风无边框桌面微字幕（若被占用会自动换用备用键）。
   点击顶部「全局接管系统麦」可一键将系统默认麦克风切为虚拟麦，让游戏/浏览器/语音软件直接发送译文语音，
   关闭接管或退出客户端时自动还原物理麦克风。开启按住说话后，默认按住 F9 发言。关闭按钮收起到托盘，右键托盘可退出。
6. 客户端把连接和设备设置保存为同目录的 client-config.json。转发程序时请使用
   原始便携包，或先在副本中移除包含个人 Token 的配置。
"@ | Set-Content -LiteralPath (Join-Path $staging 'README-另一台电脑使用说明.txt') -Encoding utf8

$backup = $null
if (Test-Path -LiteralPath $output) {
    $backup = Join-Path $parent ((Split-Path -Leaf $output) + '.backup-' + [Guid]::NewGuid().ToString('N'))
    Move-Item -LiteralPath $output -Destination $backup
}
try {
    Move-Item -LiteralPath $staging -Destination $output
}
catch {
    if ($backup -and -not (Test-Path -LiteralPath $output)) {
        Move-Item -LiteralPath $backup -Destination $output
    }
    throw
}
if ($backup) { Write-Output "Previous package preserved: $backup" }
Write-Output "VoiceBridge portable package: $output"
