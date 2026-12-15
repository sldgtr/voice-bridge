using System.Text.Json;

namespace VoiceBridge.Client;

internal sealed partial class AppController
{
    private object Snapshot() => new
    {
        config = UiConfig(), devices = devices.ForUi(), audio_apps = processes.Apps, vbcable = CableState(),
        connection = ConnectionForUi(bridge.State), server_engines = engines, engine_mode = serverMode,
        voices = voices.ValueKind == JsonValueKind.Array ? voices : JsonSerializer.SerializeToElement(Array.Empty<object>()),
        connected_clients = connectedClients, vulkan_queue_depth = vulkanQueueDepth, runtime = Runtime()
    };

    private object UiConfig()
    {
        var flat = JsonSerializer.SerializeToElement(config, BridgeJson.Options).EnumerateObject()
            .ToDictionary(x => x.Name, x => (object?)x.Value);
        flat["server_url"] = config.ServerWsUrl;
        flat["server_token"] = ConnectionAddress.ReadToken(config);
        flat["speak_input_device_id"] = config.MicDeviceId;
        flat["speak_input_device_name"] = config.MicDeviceName;
        flat["speak_gate_db"] = config.GateThresholdDb;
        flat["speak_pause_ms"] = config.PauseMs;
        flat["tts_speed"] = config.Speak.TtsSpeed;
        foreach (var name in new[] { "speak", "listen" })
        {
            var settings = config.Channel(name);
            foreach (var property in JsonSerializer.SerializeToElement(settings, BridgeJson.Options).EnumerateObject())
                flat[name + "_" + property.Name] = property.Value;
            flat[name + "_voice"] = settings.TtsVoice;
            flat[name + "_voice_alt"] = settings.TtsVoiceAlt;
        }
        return flat;
    }

    private object CableState() => new
    {
        installed = devices.CableInput is not null && devices.CableOutput is not null,
        input_device_id = devices.CableInput?.Id, output_device_id = devices.CableOutput?.Id,
        installer_bundled = false
    };

    private static object ConnectionForUi(ConnectionState state) => new
    {
        state.State,
        url = state.Url.Length == 0 ? "" : ConnectionAddress.Parse(state.Url).GetLeftPart(UriPartial.Path),
        state.RttMs,
        state.Error
    };

    private object Runtime() => new
    {
        master_enabled = config.MasterEnabled,
        speak_active = microphone.Active && (!config.PttEnabled || pttHeld),
        listen_active = listener.Active,
        ptt_held = pttHeld,
        overlay_visible = config.OverlayVisible,
        global_mic_takeover = GlobalMicTakeoverActive,
        previous_default_mic_name = SystemAudioRouting.PreviousMicrophone(devices, config, requireActive: false)?.Name ?? "",
        listen_bound_apps = listener.BoundApps,
        listen_system_fallback = listener.SystemFallback,
        listen_sample_seconds = listenSamples.Seconds,
        hotkeys = new { speak_registered = hotkeys.SpeakRegistered, overlay_registered = hotkeys.OverlayRegistered,
            active_speak_hotkey = hotkeys.ActiveSpeakHotkey, active_overlay_hotkey = hotkeys.ActiveOverlayHotkey,
            ptt_valid = hotkeys.PttValid },
        alerts = Alerts().ToArray()
    };

    private IEnumerable<AppAlert> Alerts()
    {
        if (configError is not null) yield return new("error", "CONFIG_ERROR", null, configError);
        if (censusError is not null) yield return new("error", "DEVICE_ENUMERATION_ERROR", null, censusError);
        if (bridge.State.State == "auth_failed")
            yield return new("error", "AUTH_FAILED", null, "服务器鉴权失败，请核对 Token 或重新导入连接码。");
        else if (bridge.State.State != "connected")
            yield return new("error", "SERVER_OFFLINE", null, "算力服务端尚未连接。");
        foreach (var engine in engines.EnumerateObject())
        {
            var status = engine.Value.String("status");
            if (status is "starting" or "restarting" or "degraded" or "error")
                yield return new(status == "error" ? "error" : "warn", "ENGINE_" + engine.Name.ToUpperInvariant(), null,
                    $"{engine.Name}：{status}。 {engine.Value.String("error")}".TrimEnd());
        }
        if (devices.CableInput is null || devices.CableOutput is null)
            yield return new("warn", "NO_VBCABLE", "speak", "未检测到完整的 VB-Cable 虚拟声卡。");
        if (!GlobalMicTakeoverActive && SystemAudioRouting.CableDefaultRoles(devices).Length > 0 && CanRestoreMicRouting())
            yield return new("info", "DEFAULT_MIC_STILL_VBCABLE", "speak",
                "Windows 有默认麦克风仍指向 CABLE Output，可以一键恢复物理麦克风。");
        if (config.Speak.Enabled && !config.Speak.TtsEnabled)
            yield return new("warn", "SPEAK_TTS_OFF", "speak", "发声 TTS 已关闭，对方只能从其他麦克风听到声音。");
        if (micDevice is null && (config.MicDeviceId.Length != 0 || config.MicDeviceName.Length != 0 || config.MasterEnabled))
            yield return new("error", "DEVICE_MISSING", "speak", "已绑定的麦克风离线，等待设备重新接入。");
        if (speakDevice is null && (config.Speak.OutputDeviceId.Length != 0 || config.Speak.OutputDeviceName.Length != 0))
            yield return new("error", "DEVICE_MISSING", "speak", "已绑定的发声输出声卡离线，等待设备重新接入。");
        if (listenDevice is null && (config.Listen.OutputDeviceId.Length != 0 || config.Listen.OutputDeviceName.Length != 0 || config.MasterEnabled))
            yield return new("error", "DEVICE_MISSING", "listen", "已绑定的监听输出声卡离线，等待设备重新接入。");
        if (micError is not null) yield return new("error", "MIC_CAPTURE_ERROR", "speak", micError);
        if (listenError is not null) yield return new("error", "LISTEN_CAPTURE_ERROR", "listen", listenError);
        if (playbackSpeakError is not null) yield return new("error", "SPEAK_PLAYBACK_ERROR", "speak", playbackSpeakError);
        if (playbackListenError is not null) yield return new("error", "LISTEN_PLAYBACK_ERROR", "listen", playbackListenError);
        if (!hotkeys.SpeakRegistered) yield return new("warn", "SPEAK_HOTKEY_UNAVAILABLE", "speak", "麦克风快捷键无效或已被占用。");
        if (!hotkeys.OverlayRegistered) yield return new("warn", "OVERLAY_HOTKEY_UNAVAILABLE", null, "字幕快捷键无效或已被占用。");
        if (config.PttEnabled && !hotkeys.PttValid) yield return new("error", "PTT_HOTKEY_INVALID", "speak", "按住说话快捷键无效。");
        if (listener.SystemFallback)
            yield return new("warn", "SYSTEM_LOOPBACK_ECHO", "listen", "正在抓取整机扬声器。VoiceBridge 播放期间会暂停抓音，以免重复识别自己的播报。");
        if (listener.ProcessError is { } processError)
            yield return new("warn", "PROCESS_LOOPBACK_ERROR", "listen", "部分通话进程无法采集。 " + processError);
        if (config.Listen.Enabled && !config.ListenSystemLoopback)
        {
            var missing = config.ListenProcesses.Where(name =>
                !processes.Apps.Any(app => app.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (missing.Length != 0)
                yield return new("warn", "LISTEN_APP_NOT_RUNNING", "listen", "未运行的已选软件：" + string.Join("、", missing));
            if (config.ListenProcesses.Length == 0 && config.MasterEnabled)
                yield return new("warn", "LISTEN_APP_NOT_SELECTED", "listen", "请选择需要监听的通话软件。");
        }
    }

    private void PublishRuntime()
    {
        var runtime = Runtime();
        var serialized = JsonSerializer.Serialize(runtime, BridgeJson.Options);
        if (serialized == previousRuntime) return;
        previousRuntime = serialized;
        Emit("state_patch", new { runtime });
    }

    private void Toast(string level, string message) => Emit("toast", new { level, message }, false);

    private void Emit(string name, object data, bool? onlyOverlay = null)
    {
        if (disposed) return;
        var json = JsonSerializer.Serialize(new { @event = name, data }, BridgeJson.Options);
        if (onlyOverlay != true) main.Post(json);
        if (onlyOverlay != false) overlay.Post(json);
    }
}
