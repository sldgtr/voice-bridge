# VoiceBridge

[中文说明](#中文说明) · [Server setup](server/README.md) · [Android](android/README.md) · [Protocol](PROTOCOL.md)

VoiceBridge translates both sides of a conversation on Windows. Listen to a selected application with translated captions, then speak into your microphone and send synthesized speech back to the call. A Python server runs the translation pipeline on the same PC or a separate machine.

| Component | Role |
| --- | --- |
| [client](client/) | Windows Forms, WASAPI audio capture, playback, hotkeys and microphone routing |
| [server](server/) | FastAPI, WebSocket streaming, local engine management, cloud adapters and SQLite memory |
| [ui](ui/) | WebView2 desktop controls and overlay, plus a browser workspace at `/web` |
| [android](android/) | Optional companion for syncing selected visible WeChat and QQ conversations |

## First run on Windows

Use PowerShell from the repository root. Install Python 3.12 with uv, the .NET 6 SDK with Windows Desktop support and the WebView2 Runtime. Use a writable checkout. Run the copy step only once.

```powershell
if (!(Test-Path server/config.json)) { Copy-Item server/config.example.json server/config.json }
Push-Location server
uv sync --locked
.\start-server.ps1 -Detached
Pop-Location
Invoke-RestMethod http://127.0.0.1:18100/api/v1/ping
dotnet run --project client/VoiceBridge.Client.csproj
```

The server generates a token on first start. Connect locally at `ws://127.0.0.1:18100/ws/bridge`. A successful ping confirms the server is up. To translate, configure DashScope in the client or follow the [offline setup](server/README.md) before choosing local mode. MiniMax is optional for speech synthesis. Test playback with headphones first. To route speech into another app, install [VB-CABLE](https://vb-audio.com/Cable/) separately, send output to **CABLE Input** and select **CABLE Output** as the call microphone.

Run `.\server\stop-server.ps1` to stop the server. To build a portable client, run `.\client\package-portable.ps1`. After packaging, `.\launch-local.ps1` or `Launch-VoiceBridge.vbs` starts the local server and packaged client. Share only a fresh package, as a used one can contain connection credentials.

## Privacy and network access

- The default listener is loopback only. For another device, set `host` to a trusted LAN interface or configure a TLS reverse proxy with WebSocket support. Use HTTPS/WSS outside localhost. Connection codes contain the token. Keep them private and protect the local `/api/v1/connect-info` endpoint.
- Cloud mode sends audio or text to providers and may incur charges. Copilot and voice auto-save start disabled. Codex credential access requires a separate server-side opt-in described in the [server guide](server/README.md).
- Obtain consent before capturing calls, cloning a voice or syncing messages. Review Android accessibility permissions before enabling sync. Local data and settings can contain private content.

## 中文说明

VoiceBridge 可以同时处理通话的两个方向。监听时，Windows 客户端捕获指定应用的声音，显示译文字幕并播放译音。发言时，它把麦克风里的话翻译成目标语言，合成语音后送进通话软件。Python 服务端可以和客户端装在同一台电脑，也可以单独部署。

### 第一次使用

在 Windows 上准备 Python 3.12、uv、支持 Windows 桌面的 .NET 6 SDK 和 WebView2 Runtime。在项目根目录执行上面的 PowerShell 命令。首次启动会生成随机令牌，客户端使用 `ws://127.0.0.1:18100/ws/bridge` 连接本机。

看到 ping 成功后，先在客户端填写百炼密钥，或按[服务端指南](server/README.md)准备离线引擎。MiniMax 可用于语音合成。建议先戴耳机试音，确认译音正常后再配置虚拟声卡。需要把译音送进会议软件时，请自行从 [VB-Audio 官网](https://vb-audio.com/Cable/) 下载 VB-CABLE，VoiceBridge 的发声输出选 **CABLE Input**，会议软件的麦克风选 **CABLE Output**。

桌面操作面板和悬浮字幕位于 [ui](ui/)，浏览器可访问 [本机文字工作台](http://127.0.0.1:18100/web)。[Android 伴侣](android/README.md)可通过无障碍服务同步微信、QQ 中指定联系人的可见消息。默认仅监听本机，跨设备连接前请配置可信局域网地址或支持 WebSocket 的 HTTPS 反向代理，妥善保管含令牌的连接码。

执行 `.\client\package-portable.ps1` 生成便携客户端，之后可用根目录启动脚本同时打开服务端和客户端。停止服务端请运行 `.\server\stop-server.ps1`。分发时请使用新生成的便携包，避免带出已保存的配置和凭据。

云端模式会把音频或文字发送给服务商，并可能产生费用。录音、克隆音色和同步聊天前请取得相关人员同意。Copilot 和语音自动保存默认关闭，服务端读取 Codex 凭据还需要单独授权。

## Development / 开发验证

```powershell
dotnet build client/VoiceBridge.Client.csproj
dotnet run --project client/Tests/VoiceBridge.Client.Tests.csproj
Push-Location server
uv run --locked pytest
Pop-Location
```

Server audio tests need FFmpeg. Android builds require JDK 17 and Android SDK 34. See the [Android guide](android/README.md).

[MIT](LICENSE) · [Third-party notices / 第三方声明](THIRD_PARTY_NOTICES.md)
