# VoiceBridge 架构与通信协议契约（v1.0）

---

## 1. 系统拓扑与端口分配

### 本机算力服务端（`server/`，默认监听 `127.0.0.1:18100`）
由 `server/` 统一托管并健康守护 4 个本地底层引擎（均只绑定 `127.0.0.1`）：
1. **HY-MT1.5 混元翻译** (`llama-server.exe`, Vulkan): `http://127.0.0.1:18089`
   - 默认使用 server/tools/hy-mt-vulkan/bin/llama-server.exe，优先选择 HY-MT1.5-1.8B-Q4_K_M.gguf。
   - 如果 `18089` 已存活则直接复用，不重复拉起。
2. **Qwen3-ASR（多语种主力，Vulkan）** (`audiocpp_server.exe` Vulkan): `http://127.0.0.1:18101`
   - 模型：`Qwen3-ASR-1.7B-GGUF\q8_0\qwen3-asr-1.7b-q8_0.gguf`，`family: "qwen3_asr"`，`id: "qwen3-asr"`
   - 受服务端 **全局 Vulkan 串行互斥锁** 保护（避免并发提交计算图触发 `ErrorDeviceLost`），若遇到 `ErrorDeviceLost` / 500 自动重启该子进程并通知客户端。
3. **Moonshine-ASR（极速英文专精，CPU 零显存）** (`audiocpp_server.exe` CPU): `http://127.0.0.1:18102`
   - 模型：`Moonshine-Streaming-Medium-GGUF\q8_0\moonshine-streaming-medium-q8_0.gguf`，`family: "moonshine_asr"`，`id: "moonshine-en"`
   - 运行于 CPU，0 显存占用，永不与显卡抢 Vulkan。
4. **Kokoro-TTS（中英共享单例，Vulkan）** (`audiocpp_server.exe` Vulkan): `http://127.0.0.1:18103`
   - 模型：`Kokoro-82M-GGUF\q8_0\kokoro-82m-q8_0.gguf`，`family: "kokoro_tts"`，`id: "kokoro-tts"`
   - 单实例按请求动态指定 `voice`（如英文 `af_alloy` / `af_heart`，中文 `zf_xiaoxiao` / `zm_yunxi`）。

---

## 2. 服务端 REST & WebSocket 协议

### 2.1 鉴权方式
- 服务端在 `server/config.json` 中自动持久化 `auth_token`（首次运行自动生成高强度随机 Token，也可手动修改）。
- REST 请求头：`Authorization: Bearer <token>` 或 Query `?token=<token>`。
- WebSocket 连接：`ws://<host>:<port>/ws/bridge?token=<token>&client_id=<id>&client_name=<name>`（公网支持 `wss://<domain>/ws/bridge?token=...`）。
- 仅 `/api/v1/ping` 免鉴权（返回 `{"ok": true, "service": "voice-bridge"}`）。

### 2.2 REST 接口
- `GET /api/v1/health`（需鉴权）
  ```json
  {
    "ok": true,
    "uptime_sec": 120,
    "server_version": "1.0.0",
    "engines": {
      "hy_mt": { "status": "ready", "backend": "vulkan", "latency_ms": 42, "error": null },
      "stt_qwen3": { "status": "ready", "backend": "vulkan", "latency_ms": 180, "error": null },
      "stt_moonshine": { "status": "ready", "backend": "cpu", "latency_ms": 95, "error": null },
      "tts_kokoro": { "status": "ready", "backend": "cpu", "latency_ms": 110, "error": null }
    },
    "connected_clients": 1,
    "vulkan_queue_depth": 0
  }
  ```
  `status` 取值：`"starting" | "ready" | "degraded" | "error" | "restarting" | "disabled"`。

- `GET /api/v1/voices`（需鉴权）
  返回 Kokoro 可用音色列表：
  ```json
  {
    "voices": [
      { "id": "af_alloy", "name": "Alloy (EN-US 女)", "lang": "en" },
      { "id": "af_heart", "name": "Heart (EN-US 女)", "lang": "en" },
      { "id": "am_adam", "name": "Adam (EN-US 男)", "lang": "en" },
      { "id": "zf_xiaoxiao", "name": "晓晓 (ZH-CN 女)", "lang": "zh" },
      { "id": "zf_xiaoyi", "name": "晓伊 (ZH-CN 女)", "lang": "zh" },
      { "id": "zm_yunxi", "name": "云希 (ZH-CN 男)", "lang": "zh" }
    ]
  }
  ```

- `POST /api/v1/tts/test`（需鉴权）
  Body: `{ "text": "Hello, VoiceBridge audio test.", "voice": "af_alloy", "speed": 1.0 }`
  Response: `audio/wav` 二进制音频流（客户端可直接播到目标声卡，用于一键试音）。

- `GET /api/v1/connect-info`（需鉴权，或仅限 `127.0.0.1` 免鉴权便于本机面板展示）
  ```json
  {
    "local_ws": "ws://127.0.0.1:18100/ws/bridge",
    "lan_ips": ["192.168.x.x"],
    "port": 18100,
    "public_ws": "",
    "token": "<auth_token>",
    "share_code": "vb1://<base64url json {ws, token, name}>"
  }
  ```

- `POST /api/v1/engines/restart`（需鉴权）
  Body: `{ "engine": "stt_qwen3" | "stt_moonshine" | "tts_kokoro" | "hy_mt" | "all" }`

### 2.3 WebSocket 双向消息协议（`/ws/bridge`）

#### Client → Server
1. **心跳**：`{ "type": "ping", "ts": 1733550000000 }`
2. **提交语音段进行「识别 → 翻译 → TTS」**：
   ```json
   {
     "type": "speech_segment",
     "req_id": "uuid-string",
     "channel": "speak",
     "mode": "fixed",
     "src_lang": "zh",
     "trg_lang": "en",
     "auto_pair": ["zh", "en"],
     "asr_model": "auto",
     "translate_enabled": true,
     "tts_enabled": true,
     "tts_voice": "af_alloy",
     "tts_voice_alt": "zf_xiaoxiao",
     "tts_speed": 1.0,
     "sample_rate": 16000,
     "audio_format": "wav_base64",
     "audio_b64": "<base64 encoded 16kHz mono PCM16 WAV>"
   }
   ```
   - `channel`: `"speak"`（我方发声）或 `"listen"`（监听对方）
   - `mode`: `"fixed"`（强制按 `src_lang -> trg_lang`）或 `"auto_bi"`（单通道自动中英互译：根据 ASR 识别结果自动判断源语种，若是 `auto_pair[0]` 则翻向 `auto_pair[1]` 并用 `tts_voice`，若是 `auto_pair[1]` 则翻向 `auto_pair[0]` 并用 `tts_voice_alt`）
   - `asr_model`: `"auto"`（若强制英文且 Moonshine 就绪则走 CPU Moonshine，其余走 Vulkan Qwen3-ASR）、`"qwen3"`（强制走 Qwen3-ASR）、`"moonshine"`（强制走 Moonshine）
3. **手动文本翻译+发声（应急打字说话）**：
   ```json
   {
     "type": "text_speak",
     "req_id": "uuid-string",
     "channel": "speak",
     "src_lang": "zh",
     "trg_lang": "en",
     "text": "稍等我一分钟",
     "translate_enabled": true,
     "tts_enabled": true,
     "tts_voice": "af_alloy",
     "tts_speed": 1.0
   }
   ```

#### Server → Client
1. **心跳回执**：`{ "type": "pong", "ts": 1733550000000, "server_ts": 1733550000012 }`
2. **引擎健康推送**（连接后立即推送一次，之后每 3 秒或状态变化立即推送）：
   `{ "type": "server_status", "engines": { ... }, "connected_clients": 1, "vulkan_queue_depth": 0 }`
3. **流水线阶段回报**：
   - 识别完成（第一时间出字幕，不干等翻译/TTS）：
     ```json
     {
       "type": "stage_asr",
       "req_id": "uuid",
       "channel": "speak",
       "text": "现在能听到我说话吗？",
       "detected_lang": "zh",
       "asr_engine": "qwen3-asr",
       "elapsed_ms": 210
     }
     ```
   - 翻译完成：
     ```json
     {
       "type": "stage_translate",
       "req_id": "uuid",
       "channel": "speak",
       "src_text": "现在能听到我说话吗？",
       "trg_text": "Can you hear me now?",
       "src_lang": "zh",
       "trg_lang": "en",
       "elapsed_ms": 85
     }
     ```
   - TTS 语音就绪（客户端收到后立即播入对应输出声卡）：
     ```json
     {
       "type": "stage_tts",
       "req_id": "uuid",
       "channel": "speak",
       "voice": "af_alloy",
       "audio_format": "wav_base64",
       "audio_b64": "<base64 WAV>",
       "elapsed_ms": 140
     }
     ```
   - 过滤/忽略通知（静音/幻觉词被拦截，方便 UI 轻量提示而非卡死）：
     `{ "type": "stage_skipped", "req_id": "uuid", "channel": "speak", "reason": "empty_or_hallucination" }`
   - 错误通知（绝不静默吞错！）：
     `{ "type": "stage_error", "req_id": "uuid", "channel": "speak", "stage": "asr|translate|tts", "message": "...", "recoverable": true }`

---

## 3. 客户端 C# Host ↔ WebView2 前端 JS 桥接协议

所有消息均为 JSON 字符串，经由 `window.chrome.webview.postMessage(msg)`（JS → C#）与 `window.chrome.webview.addEventListener('message', e => ...)`（C# → JS）传递。

### 3.1 JS → C# 指令（`{ "cmd": "...", "payload": { ... } }`）
- `get_init_state`：获取当前完整配置、音频设备列表、正在运行的软件音频会话列表、VB-Cable 状态、服务端连接状态、快捷键状态。
- `refresh_devices`：重新枚举输入/输出声卡与可抓取的通话软件进程列表。
- `update_config`：局部或全量保存配置（含服务端 WS URL、Token、双通道开关、设备 ID/名称、门限 dB、降噪开关、多选进程名数组、语种模式、音色、热键等），立即热生效并落盘 `client-config.json`。
- `import_share_code`：`{ "code": "vb1://..." }` 解析并应用远程连接码。
- `toggle_master`：`{ "enabled": true/false }` 一键总开关。
- `toggle_channel`：`{ "channel": "speak"|"listen", "enabled": true/false }`。
- `toggle_tts_output`：`{ "channel": "speak"|"listen", "enabled": true/false }`（显式控制是否发声，绝不隐藏）。
- `test_audio_output`：`{ "channel": "speak"|"listen", "use_tts": true/false }`：
  - `use_tts=false`：本地瞬间生成一段清脆双音测试提示音直接播到该通道输出设备；
  - `use_tts=true`：调用服务端 `/api/v1/tts/test` 合成一句真人口播播到该通道输出设备（若开启本地返听，同时在耳机播放让你确认）。
- `send_manual_text`：`{ "channel": "speak", "text": "..." }` 打字代说（经服务端翻译+TTS 播给对方）。
- `install_vbcable`：打开 VB-CABLE 官方下载页，用户自行安装。
- `restart_server_engine`：`{ "engine": "all"|"stt_qwen3"|... }`。
- `toggle_overlay`：`{ "visible": true/false, "click_through": false, "opacity": 0.9, "font_size": 18 }` 控制迷你置顶字幕条窗口。
- `overlay_drag` / `overlay_action`：供迷你字幕条窗体拖动、锁穿透、快速静音。
- `copy_connect_code`：生成本机局域网/公网一键连接码（请求本机服务端 `/api/v1/connect-info`）并复制到剪贴板。

### 3.2 C# → JS 事件（`{ "event": "...", "data": { ... } }`）
- `init_state`：完整初始状态快照：
  ```json
  {
    "config": { ... },
    "devices": {
      "inputs": [{ "id": "...", "name": "...", "is_default": true }],
      "outputs": [{ "id": "...", "name": "...", "is_default": false, "is_vbcable": true }]
    },
    "audio_apps": [
      { "process_name": "Weixin.exe", "pids": [21720], "title": "微信", "active": true, "peak": 0.12 }
    ],
    "vbcable": {
      "installed": true,
      "input_device_id": "...",
      "output_device_id": "...",
      "installer_bundled": false
    },
    "connection": {
      "state": "connected|connecting|disconnected|auth_failed",
      "url": "ws://127.0.0.1:18100/ws/bridge",
      "rtt_ms": 8,
      "error": null
    },
    "server_engines": { ... },
    "runtime": {
      "master_enabled": false,
      "speak_active": false,
      "listen_active": false,
      "ptt_held": false,
      "overlay_visible": false,
      "listen_bound_apps": [{ "process_name": "Weixin.exe", "pid": 21720, "capturing": true }],
      "alerts": [
        { "level": "error|warn", "code": "DEVICE_MISSING", "channel": "speak", "message": "..." }
      ]
    }
  }
  ```
- `meters`（高频约 15~20 FPS 推送，驱动波形电平条与门限指示）：
  ```json
  {
    "speak_in": 0.34,
    "speak_gate_open": true,
    "speak_out": 0.0,
    "listen_in": 0.18,
    "listen_gate_open": false,
    "listen_out": 0.45
  }
  ```
- `transcript_item`（实时字幕流更新，同一 `req_id` 从 `asr` → `translated` → `spoken` 原地更新）：
  ```json
  {
    "req_id": "uuid",
    "channel": "speak",
    "ts": "21:15:08",
    "src_text": "现在能听到我说话吗？",
    "trg_text": "Can you hear me now?",
    "src_lang": "zh",
    "trg_lang": "en",
    "status": "asr|translated|spoken|error",
    "tts_played": true,
    "target_device_name": "CABLE Input (VB-Audio Virtual Cable)",
    "elapsed_ms": { "asr": 210, "translate": 85, "tts": 140 },
    "error": null
  }
  ```
- `state_patch`：运行态/告警/连接态/设备热插拔变化增量推送。
- `toast`：`{ "level": "info|success|warn|error", "message": "..." }`。
