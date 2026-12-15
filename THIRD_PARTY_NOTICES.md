# Third-party notices / 第三方声明

The MIT license covers original VoiceBridge code. Third-party software, weights, voices and hosted services retain their own terms. Check the specific versions and model cards before redistribution or commercial use.

- **Gradle Wrapper** is included for Android builds. See the [Apache License 2.0](android/gradle/wrapper/LICENSE) and [Gradle distribution notices](android/gradle/wrapper/NOTICE). Gradle itself is downloaded at build time.
- **Build and runtime dependencies** are resolved separately. See [Python](server/pyproject.toml) and [lockfile](server/uv.lock) for FastAPI, Uvicorn, HTTPX, Pydantic and websockets, [Windows](client/VoiceBridge.Client.csproj) for NAudio and Microsoft WebView2, and [Android](android/app/build.gradle) for AndroidX and test dependencies. A self-contained Windows publish also includes Microsoft .NET runtime files.
- **Local inference** requires separately acquired audio.cpp servers, Qwen3-ASR, Moonshine, Kokoro, compatible voice data, eSpeak NG where needed, llama.cpp and HY-MT. Check each GGUF conversion and its underlying model license. Whispering Tiger is an optional source of compatible runtime layouts.
- **[FFmpeg](https://ffmpeg.org/)** handles media conversion and playback speed. Its licensing depends on build options. **[VB-CABLE](https://vb-audio.com/Cable/)** is an optional Windows audio driver from VB-Audio. Neither is bundled.
- **Cloud integrations** use Alibaba Cloud Model Studio (DashScope), MiniMax and an optional experimental Codex session integration. Provider access, supported models, data processing and charges depend on the user's account and provider terms.

MIT 许可覆盖 VoiceBridge 原创代码。Gradle Wrapper 随源码提供，其他依赖按需获取。模型权重、转换版本、音色、驱动、云服务和运行库各有使用与分发条件。发布自包含客户端时，请一并核对随包依赖的许可和声明。
