using System.Text.Json;

namespace VoiceBridge.Client;

internal sealed partial class AppController : IDisposable
{
    private static readonly JsonElement EmptyObject = JsonSerializer.SerializeToElement(new { });
    private readonly MainForm main;
    private readonly OverlayForm overlay;
    private readonly ConfigStore store = new(Path.Combine(AppContext.BaseDirectory, "client-config.json"));
    private readonly BridgeWsClient bridge = new();
    private readonly AudioPlaybackEngine speakPlayback = new();
    private readonly AudioPlaybackEngine listenPlayback = new();
    private readonly AudioPlaybackEngine monitorPlayback = new();
    private readonly MicCaptureEngine microphone;
    private readonly ListenCaptureEngine listener;
    private readonly VoiceSampleBuffer listenSamples = new();
    private readonly VoiceSampleRecorder voiceRecorder = new();
    private readonly GlobalHotkeyManager hotkeys = new();
    private readonly System.Windows.Forms.Timer meterTimer = new() { Interval = 55 };
    private readonly System.Windows.Forms.Timer pttTimer = new() { Interval = 20 };
    private readonly System.Windows.Forms.Timer deviceTimer = new() { Interval = 1000 };
    private readonly CancellationTokenSource stopping = new();
    private ClientConfig config;
    private AudioDevices devices = AudioDevices.Empty;
    private ProcessAudioSnapshot processes = ProcessAudioSnapshot.Empty;
    private JsonElement engines = EmptyObject;
    private JsonElement voices;
    private int connectedClients, vulkanQueueDepth;
    private AudioDevice? micDevice, speakDevice, listenDevice;
    private string? micError, listenError, playbackSpeakError, playbackListenError, censusError, configError;
    private bool started, refreshing, pttHeld, readingLocalToken;
    private volatile bool disposed;
    private double lastProcessScan = double.NegativeInfinity;
    private double lastLocalTokenAttempt = double.NegativeInfinity;
    private int speakGeneration, listenGeneration;
    private volatile bool isCloudMode;
    private string? previousRuntime;
    private string? previousDevicePatch;
    private string? previousServerStatusPatch;

    public AppController(MainForm main, OverlayForm overlay)
    {
        this.main = main;
        this.overlay = overlay;
        try { config = store.Load() with { MasterEnabled = false, GlobalMicTakeover = false }; }
        catch (Exception error)
        {
            config = new ClientConfig();
            configError = "读取客户配置失败。 " + error.Message;
        }

        microphone = new MicCaptureEngine(() => listenPlayback.IsAudible || monitorPlayback.IsAudible,
            (samples, streamed) => ScheduleSegment("speak", samples, streamed), error => Dispatch(() =>
            {
                micError = error.Message;
                PublishRuntime();
            }), () => isCloudMode, stream => ScheduleAsrStream("speak", stream));
        listener = new ListenCaptureEngine(() => speakPlayback.IsAudible || listenPlayback.IsAudible || monitorPlayback.IsAudible,
            (samples, streamed) => ScheduleSegment("listen", samples, streamed), error => Dispatch(() =>
            {
                listenError = error.Message;
                PublishRuntime();
            }), () => isCloudMode, stream => ScheduleAsrStream("listen", stream));
        microphone.Configure(config);
        listener.Configure(config);
        hotkeys.Configure(config);
        hotkeys.SpeakPressed += ToggleSpeak;
        hotkeys.OverlayPressed += ToggleOverlay;
        bridge.StateChanged += next => Dispatch(() => ConnectionChanged(next));
        bridge.MessageReceived += message => Dispatch(() => ReceiveStage(message));
        meterTimer.Tick += (_, _) => PublishMeters();
        pttTimer.Tick += (_, _) => UpdatePtt();
        deviceTimer.Tick += async (_, _) => await RefreshAsync(false);
    }

    public void Start()
    {
        started = true;
        ApplyOverlay();
        bridge.Reconnect(config);
        meterTimer.Start();
        pttTimer.Start();
        deviceTimer.Start();
        _ = RefreshAsync(true);
    }

    public async Task HandleAsync(JsonElement command, bool fromOverlay)
    {
        var cmd = command.String("cmd");
        var payload = command.Property("payload");
        switch (cmd)
        {
            case "get_init_state":
                Emit("init_state", Snapshot(), fromOverlay);
                foreach (var item in recent) Emit("transcript_item", item, fromOverlay);
                break;
            case "refresh_devices":
                await RefreshAsync(true);
                break;
            case "update_config":
                Apply(ConfigStore.Merge(config, payload));
                break;
            case "import_share_code":
                var share = ShareCode.Parse(payload.String("code") ?? "");
                Apply(config with { ServerWsUrl = share.Ws.ToString(), Token = share.Token, ServerName = share.Name });
                Toast("success", "已导入连接码，正在连接服务器。");
                break;
            case "toggle_master":
                Apply(config with { MasterEnabled = payload.Bool("enabled") ?? !config.MasterEnabled });
                break;
            case "toggle_global_mic_takeover":
                ToggleGlobalMicTakeover(payload.Bool("enabled")
                    ?? throw new ArgumentException("请指定是否开启系统麦克风接管。"));
                break;
            case "restore_default_mic":
                RestoreDefaultMic();
                break;
            case "toggle_channel":
                var channel = ReadChannel(payload);
                var current = config.Channel(channel);
                Apply(config.WithChannel(channel, current with { Enabled = payload.Bool("enabled") ?? !current.Enabled }));
                break;
            case "toggle_tts_output":
                var outputChannel = ReadChannel(payload);
                var output = config.Channel(outputChannel);
                Apply(config.WithChannel(outputChannel, output with { TtsEnabled = payload.Bool("enabled") ?? !output.TtsEnabled }));
                break;
            case "test_audio_output":
                await TestOutputAsync(ReadChannel(payload), payload.Bool("use_tts") == true);
                break;
            case "send_manual_text":
                if (ReadChannel(payload) != "speak") throw new ArgumentException("打字代说使用发声通道。");
                SendManual(payload.String("text") ?? "");
                break;
            case "get_copilot_status":
                await ReadCopilotStatusAsync();
                break;
            case "get_copilot_contact":
                await ReadCopilotContactAsync(config, payload.Int("contact_id") ?? payload.Int("id") ?? 1, stopping.Token);
                break;
            case "test_copilot":
                await TestCopilotAsync();
                break;
            case "save_memory_contact":
            case "delete_memory_contact":
            case "add_memory_loop":
            case "toggle_memory_loop":
            case "delete_memory_loop":
            case "add_glossary_term":
            case "delete_glossary_term":
                await MutateMemoryAsync(cmd, payload);
                break;
            case "send_copilot_speech":
                SendManual(payload.String("text_trg") ?? payload.String("text") ?? "", approved: true,
                    targetLanguage: payload.String("trg_lang"));
                break;
            case "get_cloud_config":
                await ReadCloudConfigAsync(config);
                break;
            case "save_cloud_config":
                await SaveCloudConfigAsync(payload);
                break;
            case "test_cloud_config":
                await TestCloudConfigAsync(payload);
                break;
            case "refresh_voices":
                await RefreshVoicesAsync(config);
                break;
            case "preview_voice":
                await PreviewVoiceAsync(payload);
                break;
            case "clone_listen_sample":
                await CloneVoiceAsync(payload, AudioPlaybackEngine.EncodeWav(listenSamples.Stitch()), "her");
                break;
            case "start_voice_record":
                StartVoiceRecord();
                break;
            case "stop_voice_record":
                StopVoiceRecord(payload.Bool("cancel") == true);
                break;
            case "clone_recorded_voice":
                await CloneVoiceAsync(payload, voiceRecorder.Wav
                    ?? throw new InvalidOperationException("请先录制至少 3 秒的麦克风样本。"), "me");
                break;
            case "pick_clone_audio_file":
                await PickCloneAudioFileAsync();
                break;
            case "clone_voice_file":
            case "clone_uploaded_voice":
                await CloneVoiceAsync(payload);
                break;
            case "delete_cloned_voice":
                await DeleteClonedVoiceAsync(payload);
                break;
            case "install_vbcable":
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://vb-audio.com/Cable/") { UseShellExecute = true });
                break;
            case "restart_server_engine":
                var engine = payload.String("engine") ?? "all";
                if (engine is not ("all" or "stt_qwen3" or "stt_moonshine" or "tts_kokoro" or "hy_mt"))
                    throw new ArgumentException("未知的服务端引擎。");
                await bridge.RestartAsync(config, engine, stopping.Token);
                Toast("success", "服务端已接受重启请求。");
                break;
            case "toggle_overlay":
                Apply(config with
                {
                    OverlayVisible = payload.Bool("visible") ?? !config.OverlayVisible,
                    OverlayClickThrough = payload.Bool("click_through") ?? config.OverlayClickThrough,
                    OverlayOpacity = payload.Property("opacity") is { ValueKind: JsonValueKind.Number } opacity
                        ? opacity.GetDouble() : config.OverlayOpacity,
                    OverlayFontSize = payload.Int("font_size") ?? config.OverlayFontSize
                });
                break;
            case "overlay_drag":
                if (fromOverlay) overlay.StartDrag();
                break;
            case "overlay_action":
                HandleOverlayAction(payload);
                break;
            case "copy_connect_code":
                await ShareInfoAsync(payload, true);
                break;
            case "get_share_info":
                await ShareInfoAsync(payload, false);
                break;
            case "save_public_ws":
                var publicWs = payload.String("public_ws")?.Trim() ?? "";
                if (publicWs.Length > 0) publicWs = ConnectionAddress.Parse(publicWs).ToString();
                Apply(ConfigStore.Merge(config, JsonSerializer.SerializeToElement(new { public_ws = publicWs })));
                await ShareInfoAsync(payload, false);
                Toast("success", "公网地址已保存到本客户端的连接码设置。");
                break;
            default:
                throw new ArgumentException("未知的 VoiceBridge 界面指令。");
        }
    }

    public void ReportUiError(Exception error)
    {
        if (disposed) return;
        Toast(error is OperationCanceledException ? "info" : "error", error.Message);
        Emit("state_patch", new { config = UiConfig(), runtime = Runtime() });
    }

    public void ToggleSpeak() => RunUiAction(() =>
    {
        if (!config.MasterEnabled)
            Apply(config with { MasterEnabled = true, Speak = config.Speak with { Enabled = true } });
        else
            Apply(config with { Speak = config.Speak with { Enabled = !config.Speak.Enabled } });
    });

    public void ToggleOverlay() => RunUiAction(() => Apply(config with { OverlayVisible = !config.OverlayVisible }));

    private void RunUiAction(Action action)
    {
        try { action(); }
        catch (Exception error) { ReportUiError(error); }
    }

    private void HandleOverlayAction(JsonElement payload)
    {
        switch (payload.String("action"))
        {
            case "toggle_master":
                Apply(config with { MasterEnabled = !config.MasterEnabled });
                break;
            case "toggle_speak":
            case "toggle_mute":
                ToggleSpeak();
                break;
            case "hide":
            case "close":
                Apply(config with { OverlayVisible = false });
                break;
            case "toggle_click_through":
            case "toggle_clickthrough":
            case "lock":
                Apply(config with { OverlayClickThrough = payload.Bool("enabled") ?? !config.OverlayClickThrough });
                break;
            case "drag":
                overlay.StartDrag();
                break;
            case "font_up":
                Apply(config with { OverlayFontSize = Math.Clamp(config.OverlayFontSize + 2, 14, 36) });
                break;
            case "font_down":
                Apply(config with { OverlayFontSize = Math.Clamp(config.OverlayFontSize - 2, 14, 36) });
                break;
            case "toggle_bilingual":
                Apply(config with { OverlayShowSource = !config.OverlayShowSource });
                break;
            default:
                throw new ArgumentException("未知的字幕窗操作。");
        }
    }

    private static string ReadChannel(JsonElement payload) =>
        payload.String("channel") is ("speak" or "listen") and var channel ? channel
        : throw new ArgumentException("请选择发声或监听通道。");

    private void Apply(ClientConfig next)
    {
        var before = config;
        next = BindDevices((next with
        {
            GlobalMicTakeover = before.GlobalMicTakeover, PreviousDefaultMicId = before.PreviousDefaultMicId
        }).Normalize(), before);
        store.Save(next, preserveMicRouting: true);
        configError = null;
        config = next;
        var connectionChanged = before.ServerWsUrl != next.ServerWsUrl || before.Token != next.Token
            || before.ClientId != next.ClientId || before.ClientName != next.ClientName;
        var commonDspChanged = before.DenoiseEnabled != next.DenoiseEnabled || before.HighpassEnabled != next.HighpassEnabled
            || before.MaxPhraseSec != next.MaxPhraseSec;
        if (commonDspChanged || before.GateThresholdDb != next.GateThresholdDb || before.PauseMs != next.PauseMs
            || before.EchoGuardEnabled != next.EchoGuardEnabled) microphone.Configure(next);
        if (commonDspChanged || before.ListenGateDb != next.ListenGateDb || before.ListenPauseMs != next.ListenPauseMs)
            listener.Configure(next);
        if (before.HotkeySpeak != next.HotkeySpeak || before.HotkeyOverlay != next.HotkeyOverlay || before.PttKey != next.PttKey)
            hotkeys.Configure(next);
        if (before.PttEnabled != next.PttEnabled || before.PttKey != next.PttKey)
        {
            microphone.SetAccepting(false);
            pttHeld = false;
        }

        if (connectionChanged || (before.MasterEnabled && !next.MasterEnabled))
        {
            Interrupt("speak", "同传已暂停或服务器连接已切换。");
            Interrupt("listen", "同传已暂停或服务器连接已切换。");
        }
        else
        {
            if (before.Speak.Enabled && !next.Speak.Enabled) Interrupt("speak", "发声通道已暂停。");
            if (before.Listen.Enabled && !next.Listen.Enabled) Interrupt("listen", "监听通道已暂停。");
        }
        if ((before.Speak.TtsEnabled && !next.Speak.TtsEnabled) || before.Speak.OutputDeviceId != next.Speak.OutputDeviceId)
        {
            speakPlayback.Stop();
            monitorPlayback.Stop();
            playbackSpeakError = null;
        }
        if ((before.Listen.TtsEnabled && !next.Listen.TtsEnabled) || before.Listen.OutputDeviceId != next.Listen.OutputDeviceId)
        {
            listenPlayback.Stop();
            monitorPlayback.Stop();
            playbackListenError = null;
        }
        if (before.SpeakMonitorLocal && !next.SpeakMonitorLocal) monitorPlayback.Stop();
        if (connectionChanged)
        {
            previousServerStatusPatch = null;
            previouslyConnected = false;
            ResetServerMode();
            engines = EmptyObject;
            voices = default;
            connectedClients = vulkanQueueDepth = 0;
            bridge.Reconnect(next);
        }
        ApplyOverlay();
        RebindAudio();
        Emit("state_patch", new { config = UiConfig(), runtime = Runtime() });
    }

    private void ApplyOverlay()
    {
        if (started) overlay.Apply(config);
        main.SetTrayState(config.MasterEnabled && config.Speak.Enabled, config.OverlayVisible);
    }

    private void UpdatePtt()
    {
        if (disposed) return;
        var canSpeak = started && config.MasterEnabled && config.Speak.Enabled && bridge.State.State == "connected";
        var held = canSpeak && config.PttEnabled && hotkeys.IsPttHeld();
        var previous = pttHeld;
        pttHeld = held;
        if (config.PttEnabled && previous != held)
        {
            if (held) microphone.SetInput(micDevice?.Id);
            microphone.SetAccepting(held, sendPending: !held && canSpeak);
            if (!held) microphone.SetInput(null);
            PublishRuntime();
        }
        else
        {
            microphone.SetAccepting(canSpeak && (!config.PttEnabled || held));
        }
    }

    private void Dispatch(Action action)
    {
        if (disposed || main.IsDisposed || !main.IsHandleCreated) return;
        try
        {
            main.BeginInvoke(new Action(() =>
            {
                if (!disposed) RunUiAction(action);
            }));
        }
        catch (InvalidOperationException) { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        RestoreMicOnExit();
        micRoutingMutex.Dispose();
        stopping.Cancel();
        meterTimer.Dispose();
        pttTimer.Dispose();
        deviceTimer.Dispose();
        hotkeys.Dispose();
        voiceRecorder.Dispose();
        bridge.Dispose();
        microphone.Dispose();
        listener.Dispose();
        speakPlayback.Dispose();
        listenPlayback.Dispose();
        monitorPlayback.Dispose();
        stopping.Dispose();
    }
}
