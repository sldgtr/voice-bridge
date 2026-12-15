using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace VoiceBridge.Client;

internal static class BridgeJson
{
    private sealed class SnakeCase : JsonNamingPolicy
    {
        public override string ConvertName(string name) =>
            Regex.Replace(name, "([a-z0-9])([A-Z])", "$1_$2").ToLowerInvariant();
    }

    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = new SnakeCase()
    };

    public static string? String(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item)
            && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    public static bool? Bool(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item)
            && item.ValueKind is JsonValueKind.True or JsonValueKind.False ? item.GetBoolean() : null;

    public static int? Int(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item)
            && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var result) ? result : null;

    public static JsonElement Property(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) ? item : default;
}

internal sealed record ChannelConfig
{
    public bool Enabled { get; init; } = true;
    public bool TranslateEnabled { get; init; } = true;
    public bool TtsEnabled { get; init; } = true;
    public string Mode { get; init; } = "fixed";
    public string SrcLang { get; init; } = "zh";
    public string TrgLang { get; init; } = "en";
    public string[] AutoPair { get; init; } = new[] { "zh", "en" };
    public string AsrModel { get; init; } = "auto";
    public string TtsVoice { get; init; } = "af_alloy";
    public string TtsVoiceAlt { get; init; } = "zf_xiaoxiao";
    public double TtsSpeed { get; init; } = 1.0;
    public string OutputDeviceId { get; init; } = "";
    public string OutputDeviceName { get; init; } = "";
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }

    public ChannelConfig Normalize() => this with
    {
        Mode = Mode == "auto_bi" ? Mode : "fixed",
        AsrModel = AsrModel is "qwen3" or "moonshine" ? AsrModel : "auto",
        SrcLang = string.IsNullOrWhiteSpace(SrcLang) ? "zh" : SrcLang.Trim(),
        TrgLang = string.IsNullOrWhiteSpace(TrgLang) ? "en" : TrgLang.Trim(),
        AutoPair = AutoPair is { Length: 2 } && AutoPair.All(x => x is "zh" or "en")
            && AutoPair[0] != AutoPair[1] ? AutoPair : new[] { "zh", "en" },
        TtsVoice = string.IsNullOrWhiteSpace(TtsVoice) ? "af_alloy" : TtsVoice.Trim(),
        TtsVoiceAlt = string.IsNullOrWhiteSpace(TtsVoiceAlt) ? "zf_xiaoxiao" : TtsVoiceAlt.Trim(),
        TtsSpeed = Math.Clamp(TtsSpeed, 0.5, 2.0),
        OutputDeviceId = OutputDeviceId?.Trim() ?? "",
        OutputDeviceName = OutputDeviceName?.Trim() ?? ""
    };
}

internal sealed record ClientConfig
{
    internal const string DefaultSpeakHotkey = "Ctrl+Alt+M";
    internal const string DefaultOverlayHotkey = "Ctrl+Alt+L";

    public string ServerWsUrl { get; init; } = "ws://127.0.0.1:18100/ws/bridge";
    public string Token { get; init; } = "";
    public string ServerName { get; init; } = "";
    public string ClientId { get; init; } = Guid.NewGuid().ToString();
    public string ClientName { get; init; } = Environment.MachineName;
    public bool MasterEnabled { get; init; }
    public string MicDeviceId { get; init; } = "";
    public string MicDeviceName { get; init; } = "";
    public bool GlobalMicTakeover { get; init; }
    public string PreviousDefaultMicId { get; init; } = "";
    public string[] ListenProcesses { get; init; } = new[] { "Weixin.exe" };
    public bool ListenSystemLoopback { get; init; }
    public bool DenoiseEnabled { get; init; } = true;
    public bool HighpassEnabled { get; init; } = true;
    public double GateThresholdDb { get; init; } = -38;
    public int PauseMs { get; init; } = 700;
    public double ListenGateDb { get; init; } = -42;
    public int ListenPauseMs { get; init; } = 650;
    public int MaxPhraseSec { get; init; } = 15;
    public bool EchoGuardEnabled { get; init; } = true;
    public bool SpeakMonitorLocal { get; init; }
    public double SpeakMonitorVolume { get; init; } = 0.35;
    public string HotkeySpeak { get; init; } = DefaultSpeakHotkey;
    public string HotkeyOverlay { get; init; } = DefaultOverlayHotkey;
    public bool PttEnabled { get; init; }
    public string PttKey { get; init; } = "F9";
    public bool OverlayVisible { get; init; }
    public bool OverlayClickThrough { get; init; }
    public double OverlayOpacity { get; init; } = 0.9;
    public int OverlayFontSize { get; init; } = 18;
    public bool OverlayShowSource { get; init; } = true;
    public ChannelConfig Speak { get; init; } = new();
    public ChannelConfig Listen { get; init; } = new()
    {
        SrcLang = "en", TrgLang = "zh", AutoPair = new[] { "en", "zh" },
        TtsVoice = "zf_xiaoxiao", TtsVoiceAlt = "af_alloy"
    };
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }

    public ChannelConfig Channel(string name) => name == "speak" ? Speak : Listen;

    public ClientConfig WithChannel(string name, ChannelConfig channel) =>
        name == "speak" ? this with { Speak = channel } : this with { Listen = channel };

    public ClientConfig Normalize()
    {
        var url = ServerWsUrl?.Trim() ?? "";
        if (url.Length > 0) url = ConnectionAddress.Parse(url).ToString();
        return this with
        {
            ServerWsUrl = url,
            Token = Token?.Trim() ?? "",
            ServerName = ServerName?.Trim() ?? "",
            ClientId = string.IsNullOrWhiteSpace(ClientId) ? Guid.NewGuid().ToString() : ClientId.Trim(),
            ClientName = string.IsNullOrWhiteSpace(ClientName) ? Environment.MachineName : ClientName.Trim(),
            MicDeviceId = MicDeviceId?.Trim() ?? "",
            MicDeviceName = MicDeviceName?.Trim() ?? "",
            PreviousDefaultMicId = PreviousDefaultMicId?.Trim() ?? "",
            ListenProcesses = (ListenProcesses ?? Array.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(ProcessAudioEnumerator.NormalizeName).Where(x => x.Length != 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            GateThresholdDb = Math.Clamp(GateThresholdDb, -80, 0),
            PauseMs = Math.Clamp(PauseMs, 150, 5000),
            ListenGateDb = Math.Clamp(ListenGateDb, -80, 0),
            ListenPauseMs = Math.Clamp(ListenPauseMs, 150, 5000),
            MaxPhraseSec = Math.Clamp(MaxPhraseSec, 1, 60),
            SpeakMonitorVolume = Math.Clamp(SpeakMonitorVolume, 0, 1),
            HotkeySpeak = HotkeySpeak?.Trim() ?? "",
            HotkeyOverlay = HotkeyOverlay?.Trim() ?? "",
            PttKey = PttKey?.Trim() ?? "",
            OverlayOpacity = Math.Clamp(OverlayOpacity, 0.15, 1),
            OverlayFontSize = Math.Clamp(OverlayFontSize, 10, 72),
            Speak = (Speak ?? new ClientConfig().Speak).Normalize(),
            Listen = (Listen ?? new ClientConfig().Listen).Normalize()
        };
    }
}

internal sealed class ConfigStore
{
    private readonly string path;
    public ConfigStore(string path) => this.path = path;

    public ClientConfig Load()
    {
        if (!File.Exists(path)) return new ClientConfig();
        var data = File.ReadAllText(path);
        using var document = JsonDocument.Parse(data);
        return Merge(new ClientConfig(), document.RootElement);
    }

    public string ReadPreviousDefaultMicId() => ReadRoutingConfig().String("previous_default_mic_id")?.Trim() ?? "";

    private JsonElement ReadRoutingConfig()
    {
        try
        {
            using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(input);
            var wrapped = document.RootElement.Property("config");
            return (wrapped.ValueKind == JsonValueKind.Object ? wrapped : document.RootElement).Clone();
        }
        catch (FileNotFoundException) { return default; }
        catch (JsonException) { return default; }
    }

    public void Save(ClientConfig config, bool preserveMicRouting = false)
    {
        using var writeMutex = new Mutex(false, @"Local\VoiceBridge.ClientConfigWrite");
        try { writeMutex.WaitOne(); }
        catch (AbandonedMutexException) { }
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (preserveMicRouting)
            {
                // Settings writes from another open window must retain the active owner's recovery record.
                var saved = ReadRoutingConfig();
                var active = saved.Bool("global_mic_takeover") == true;
                config = config with
                {
                    GlobalMicTakeover = active,
                    PreviousDefaultMicId = saved.String("previous_default_mic_id") ?? config.PreviousDefaultMicId,
                    MicDeviceId = active ? saved.String("mic_device_id") ?? config.MicDeviceId : config.MicDeviceId,
                    MicDeviceName = active ? saved.String("mic_device_name") ?? config.MicDeviceName : config.MicDeviceName
                };
            }
            var options = new JsonSerializerOptions(BridgeJson.Options) { WriteIndented = true };
            File.WriteAllText(temporary, JsonSerializer.Serialize(config, options));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            finally { writeMutex.ReleaseMutex(); }
        }
    }

    internal static ClientConfig Merge(ClientConfig current, JsonElement patch)
    {
        if (patch.ValueKind != JsonValueKind.Object) throw new ArgumentException("配置必须是 JSON 对象。");
        var normalized = JsonNode.Parse(patch.GetRawText())!.AsObject();
        if (normalized["config"] is JsonObject wrapped) normalized = wrapped;
        ApplyAliases(normalized);
        if (normalized["server_ws_url"] is JsonValue address && address.TryGetValue<string>(out var ws)
            && !normalized.ContainsKey("token") && ws.Length > 0 && current.ServerWsUrl.Length > 0
            && ConnectionAddress.Parse(ws).IsLoopback && !ConnectionAddress.Parse(current.ServerWsUrl).IsLoopback)
            normalized["token"] = "";
        var document = JsonSerializer.SerializeToNode(current, BridgeJson.Options)!.AsObject();
        MergeObjects(document, normalized);
        return document.Deserialize<ClientConfig>(BridgeJson.Options)!.Normalize();
    }

    private static void MergeObjects(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            if (value is JsonObject nested && target[key] is JsonObject existing)
                MergeObjects(existing, nested);
            else
                target[key] = value is null ? null : JsonNode.Parse(value.ToJsonString());
        }
    }

    private static void ApplyAliases(JsonObject patch)
    {
        MoveAlias(patch, "ws_url", patch, "server_ws_url");
        MoveAlias(patch, "server_url", patch, "server_ws_url");
        MoveAlias(patch, "auth_token", patch, "token");
        MoveAlias(patch, "server_token", patch, "token");
        MoveAlias(patch, "capture_system_audio", patch, "listen_system_loopback");
        MoveAlias(patch, "listen_fallback_system", patch, "listen_system_loopback");
        MoveAlias(patch, "noise_suppression_enabled", patch, "denoise_enabled");
        MoveAlias(patch, "denoise_audio", patch, "denoise_enabled");
        MoveAlias(patch, "ptt_hotkey", patch, "ptt_key");
        MoveAlias(patch, "ptt_virtual_key", patch, "ptt_key");
        if (patch["ptt_key"] is JsonValue ptt && ptt.TryGetValue<int>(out var virtualKey))
            patch["ptt_key"] = "0x" + virtualKey.ToString("X");
        MoveAlias(patch, "speak_gate_db", patch, "gate_threshold_db");
        MoveAlias(patch, "speak_pause_ms", patch, "pause_ms");
        MoveAlias(patch, "speak_hotkey", patch, "hotkey_speak");
        MoveAlias(patch, "overlay_hotkey", patch, "hotkey_overlay");
        MoveAlias(patch, "input_device_id", patch, "mic_device_id");
        MoveAlias(patch, "input_device_name", patch, "mic_device_name");
        MoveAlias(patch, "speak_input_device_id", patch, "mic_device_id");
        MoveAlias(patch, "speak_input_device_name", patch, "mic_device_name");
        if (patch["server"] is JsonObject server)
        {
            MoveAlias(server, "ws_url", patch, "server_ws_url");
            MoveAlias(server, "url", patch, "server_ws_url");
            MoveAlias(server, "token", patch, "token");
        }
        if (patch.TryGetPropertyValue("tts_speed", out var speed))
        {
            foreach (var channel in new[] { "speak", "listen" })
            {
                var flatName = channel + "_tts_speed";
                var nested = patch[channel] as JsonObject;
                if (!patch.ContainsKey(flatName) && nested?.ContainsKey("tts_speed") != true)
                    patch[flatName] = speed is null ? null : JsonNode.Parse(speed.ToJsonString());
            }
            patch.Remove("tts_speed");
        }
        foreach (var channel in new[] { "speak", "listen" })
        {
            MoveAlias(patch, channel + "_voice", patch, channel + "_tts_voice");
            MoveAlias(patch, channel + "_voice_alt", patch, channel + "_tts_voice_alt");
            var fields = new[] { "enabled", "translate_enabled", "tts_enabled", "mode", "src_lang", "trg_lang",
                "auto_pair", "asr_model", "tts_voice", "tts_voice_alt", "tts_speed", "output_device_id", "output_device_name" };
            if (patch[channel] is not JsonObject && !fields.Any(field => patch.ContainsKey(channel + "_" + field)))
                continue;
            var settings = patch[channel] as JsonObject ?? new JsonObject();
            if (patch[channel] is null) patch[channel] = settings;
            foreach (var field in fields) MoveAlias(patch, channel + "_" + field, settings, field);
            if (channel == "speak")
            {
                MoveAlias(settings, "input_device_id", patch, "mic_device_id");
                MoveAlias(settings, "input_device_name", patch, "mic_device_name");
            }
        }
    }

    private static void MoveAlias(JsonObject from, string alias, JsonObject to, string canonical)
    {
        if (!from.TryGetPropertyValue(alias, out var value)) return;
        from.Remove(alias);
        if (!to.ContainsKey(canonical)) to[canonical] = value;
    }
}
