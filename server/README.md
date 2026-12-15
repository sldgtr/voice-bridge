# VoiceBridge server / 服务端

## Start / 启动

Run in this directory with Python 3.12 and uv. 在本目录执行以下命令，已有配置会保留。

```powershell
if (!(Test-Path config.json)) { Copy-Item config.example.json config.json }
uv sync --locked
.\start-server.ps1 -Detached
Invoke-RestMethod http://127.0.0.1:18100/api/v1/ping
```

Omit `-Detached` for foreground logs. Stop with `.\stop-server.ps1`. Run `uv run --locked pytest` with FFmpeg available.

首次运行时，缺失或为空的 `auth_token` 会被替换为随机令牌并写回配置。后台日志位于 `logs/`。本机直连可通过 `/api/v1/connect-info` 取得令牌和连接码。带令牌访问 `/api/v1/health` 才能看到引擎状态。轮换令牌会断开现有连接。

The default bind address is `127.0.0.1:18100`. For LAN clients, choose an appropriate interface and restart. A generated LAN code alone does not change the listener. Forward the original Host and forwarding headers through a trusted TLS proxy. Treat `config.json`, connection codes, logs and `data/memory.db` as private. The database is created at startup. An existing legacy database at `wingman_db_path` may be imported on initialization.

## Cloud / 云端

Default mode is `cloud_bailian`. Supply your own `dashscope_api_key` and region for recognition, translation and Bailian speech. For MiniMax speech, set `tts_provider` to `minimax` and provide `minimax_api_key`. 默认示例不含任何密钥，启动服务本身无需云端账号。请核对服务商区域、费用及数据处理条款。

## Offline / 离线

Set environment variables **before** the first launch, or edit the persisted model path afterwards. Paths below are relative to this directory unless overridden. All engines and weights are separate downloads.

1. Set `VOICEBRIDGE_HY_ROOT` (default `tools/hy-mt-vulkan`). Put Vulkan llama.cpp in `bin/llama-server.exe` and HY-MT weights in `models/`. The first choice is `HY-MT1.5-1.8B-Q4_K_M.gguf`, followed by the first sorted GGUF. A healthy process on loopback port 18089 can be reused.
2. Set `VOICEBRIDGE_AUDIO_APP` (default `tools/audio`). Under it, supply `.cache/audio.cpp/runtime/v0.8.1-windows-x86_64-{cpu,vulkan}/audiocpp_server.exe` for each backend. For speech synthesis, configure `AUDIOCPP_ESPEAK_LIBRARY` and `AUDIOCPP_ESPEAK_DATA` if the eSpeak NG files are outside `audioWhisper/_internal/espeakng_loader/`.
3. Copy each `runtime/*.example.json` to the same name without `.example`. Set each model's `path` to an absolute local GGUF path. The sample relative paths assume `runtime/models/`. Keep the IDs and ports intact. Qwen3-ASR uses Vulkan on 18101, Moonshine uses CPU on 18102, and Kokoro uses Vulkan on 18103.
4. Install FFmpeg on PATH or set `VOICEBRIDGE_FFMPEG` to its executable. Set `engine_mode` to `local_offline` and `tts_provider` to `local`, restart and inspect health.

混元优先选择 **Q4_K_M**，找不到时按文件名排序选第一个 GGUF。如需指定 **Q6_K**，请在 `config.json` 中把 `hy_mt_model` 改成对应文件的绝对路径。首次生成的配置会保存模型路径，之后修改环境变量时也请检查该字段。音频引擎模板需要复制、去掉文件名中的 `.example` 并填写实际权重路径。FFmpeg 用于参考音频转码和语速调整。

## Copilot / 凭据与记忆

Copilot and automatic voice saving default to off. Credential access is independent of client settings. Only set `$env:VOICEBRIDGE_ALLOW_CODEX_AUTH = '1'` on the server if you want the experimental integration to read and potentially refresh the session in `~/.codex/auth.json`. Start in the foreground from that shell to inherit the variable. Enable `copilot_enabled` for conversation suggestions. A supported account and model are required.

授权后，服务端可以读取并在刷新时改写本机登录文件，相关功能可能向外部服务发送对话、截图或上下文。只向可信客户端开放服务。取消授权时，移除该环境变量并重启服务。关闭语音自动保存不会删除历史记录或阻止主动导入的聊天数据写入本地数据库。
