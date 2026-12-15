using System.Text.Json;

namespace VoiceBridge.Client;

internal sealed partial class AppController
{
    internal const int CloneFileLimit = 15 * 1024 * 1024;
    private const string CloudConfigPath = "/api/v1/cloud-config";
    private long lastVoiceRecordStatus;

    private bool IsCurrentServer(ClientConfig requested) => !disposed
        && config.ServerWsUrl == requested.ServerWsUrl && config.Token == requested.Token;

    private async Task ReadCloudConfigAsync(ClientConfig requested)
    {
        var data = await bridge.GetJsonAsync(requested, CloudConfigPath, stopping.Token);
        if (IsCurrentServer(requested)) PublishCloudConfig(data);
    }

    private async Task SaveCloudConfigAsync(JsonElement payload)
    {
        var requested = config;
        var data = await bridge.PutJsonAsync(requested, CloudConfigPath, ConfigPayload(payload), stopping.Token);
        Toast("success", "云端配置已保存。");
        if (!IsCurrentServer(requested)) return;
        PublishCloudConfig(data, saved: true);
        await RefreshVoicesAsync(requested);
    }

    private async Task TestCloudConfigAsync(JsonElement payload)
    {
        var requested = config;
        var data = await bridge.PostJsonAsync(requested, CloudConfigPath + "/test", ConfigPayload(payload), stopping.Token);
        if (IsCurrentServer(requested)) Emit("cloud_test_result", data, false);
    }

    private void PublishCloudConfig(JsonElement response, bool saved = false)
    {
        var data = ConfigPayload(response);
        if ((saved || !explicitServerMode) && data.String("engine_mode") is { } mode && SetServerMode(mode))
            Emit("state_patch", new { engine_mode = serverMode });
        Emit("cloud_config", data, false);
    }

    private static JsonElement ConfigPayload(JsonElement data)
    {
        if (data.Property("config") is { ValueKind: JsonValueKind.Object } wrapped) return wrapped;
        if (data.Property("cloud_config") is { ValueKind: JsonValueKind.Object } cloud) return cloud;
        return data.ValueKind == JsonValueKind.Object ? data : EmptyObject;
    }

    private void StartVoiceRecord()
    {
        var device = micDevice ?? throw new InvalidOperationException("请先选择一个可用的物理麦克风。");
        voiceRecorder.Start(device.Id);
        lastVoiceRecordStatus = Environment.TickCount64;
        Emit("voice_record_status", new { recording = true, ready = false, seconds = 0d, peak = 0f }, false);
    }

    private void StopVoiceRecord(bool cancel)
    {
        var (ready, seconds) = voiceRecorder.Stop(cancel);
        Emit("voice_record_status", new { recording = false, ready, seconds = Math.Round(seconds, 1), peak = 0f }, false);
        if (!cancel && !ready) Toast("warn", "录音不足 3 秒，请重新录制。");
    }

    private void PublishVoiceRecording()
    {
        if (voiceRecorder.Status() is not { } status) return;
        if (status.Error is { } error)
        {
            StopVoiceRecord(cancel: true);
            Toast("error", "麦克风录音失败。 " + error.Message);
            return;
        }
        if (status.Full)
        {
            StopVoiceRecord(cancel: false);
            return;
        }
        var now = Environment.TickCount64;
        if (now - lastVoiceRecordStatus < 150) return;
        lastVoiceRecordStatus = now;
        Emit("voice_record_status", new
        {
            recording = true, ready = false, seconds = Math.Round(status.Seconds, 1), peak = status.Peak
        }, false);
    }

    private async Task PickCloneAudioFileAsync()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "选择声线复刻样本",
            Filter = "音频文件 (*.wav;*.mp3;*.m4a;*.ogg;*.flac)|*.wav;*.mp3;*.m4a;*.ogg;*.flac",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(main) != DialogResult.OK) return;
        var format = NormalizeCloneFormat(Path.GetExtension(dialog.FileName));
        await using var input = File.OpenRead(dialog.FileName);
        if (input.Length is <= 0 or > CloneFileLimit)
            throw new InvalidOperationException("音频文件必须大于 0 字节，且大小不得超过 15 MB。");
        using var buffer = new MemoryStream((int)input.Length);
        await input.CopyToAsync(buffer, stopping.Token);
        var bytes = buffer.ToArray();
        Emit("picked_clone_audio", new
        {
            filename = Path.GetFileName(dialog.FileName), audio_format = format,
            audio_b64 = Convert.ToBase64String(bytes), size_bytes = bytes.Length
        }, false);
    }

    private static string NormalizeCloneFormat(string? format) => format?.Trim().TrimStart('.').ToLowerInvariant() switch
    {
        "wav" => "wav",
        "mp3" => "mp3",
        "m4a" => "m4a",
        "ogg" => "ogg",
        "flac" => "flac",
        _ => throw new ArgumentException("请选择 WAV、MP3、M4A、OGG 或 FLAC 音频。")
    };

    private async Task CloneVoiceAsync(JsonElement payload, byte[]? wav = null, string defaultOwner = "custom")
    {
        var name = payload.String("name")?.Trim();
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("请输入声线名称。");
        var assign = payload.String("assign_channel");
        if (!string.IsNullOrEmpty(assign) && assign is not ("speak" or "listen"))
            throw new ArgumentException("请选择发声或监听通道。");
        var format = wav is not null ? "wav" : NormalizeCloneFormat(payload.String("audio_format"));
        var audio = wav is not null ? Convert.ToBase64String(wav) : payload.String("audio_b64");
        if (string.IsNullOrEmpty(audio) || audio.Length > ((CloneFileLimit + 2) / 3) * 4)
            throw new ArgumentException("请选择音频样本，文件大小不得超过 15 MB。");
        if (wav is null && Convert.FromBase64String(audio).Length is <= 0 or > CloneFileLimit)
            throw new ArgumentException("请选择音频样本，文件大小不得超过 15 MB。");

        var requested = config;
        var result = await bridge.PostJsonAsync(requested, "/api/v1/voices/clone", new
        {
            name, owner = payload.String("owner") ?? defaultOwner, provider = payload.String("provider"),
            language_hint = payload.String("language_hint") ?? "", audio_b64 = audio, audio_format = format
        }, stopping.Token);
        if (!IsCurrentServer(requested)) return;
        var voice = result.Property("voice");
        var id = voice.String("id") ?? voice.String("voice_id") ?? result.String("voice_id") ?? result.String("id");
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidDataException("声线复刻响应缺少音色 ID。");
        Emit("voice_cloned", result, false);
        Toast("success", $"已复刻「{name}」。");
        var refresh = Task.WhenAll(RefreshVoicesAsync(requested), ReadCloudConfigAsync(requested));
        try
        {
            if (assign is "speak" or "listen")
                Apply(config.WithChannel(assign, config.Channel(assign) with
                {
                    TtsVoice = id,
                    TtsVoiceAlt = isCloudMode ? id : config.Channel(assign).TtsVoiceAlt
                }));
        }
        finally { await refresh; }
    }

    private async Task DeleteClonedVoiceAsync(JsonElement payload)
    {
        var id = payload.String("voice_id") ?? payload.String("id");
        if (string.IsNullOrWhiteSpace(id) || id is "." or "..") throw new ArgumentException("请选择要删除的声线。");
        var requested = config;
        await bridge.DeleteAsync(requested, "/api/v1/voices/" + Uri.EscapeDataString(id), stopping.Token);
        if (!IsCurrentServer(requested)) return;
        await Task.WhenAll(RefreshVoicesAsync(requested), ReadCloudConfigAsync(requested));
        if (!IsCurrentServer(requested)) return;

        var channels = new[] { "speak", "listen" };
        var affected = channels.Where(channel =>
        {
            var options = config.Channel(channel);
            return options.TtsVoice == id || options.TtsVoiceAlt == id;
        }).ToArray();
        if (affected.Length == 0)
        {
            Toast("success", "已删除声线。");
            return;
        }

        var available = voices.ValueKind == JsonValueKind.Array
            ? voices.EnumerateArray().ToArray() : Array.Empty<JsonElement>();
        var preferred = isCloudMode ? new[] { "longanhuan_v3.1" } : new[] { "af_alloy", "zf_xiaoxiao" };
        var fallback = preferred.Select(id => available.FirstOrDefault(voice => voice.String("id") == id))
            .FirstOrDefault(voice => voice.ValueKind == JsonValueKind.Object);
        if (fallback.ValueKind != JsonValueKind.Object && available.Length > 0) fallback = available[0];
        var fallbackId = fallback.String("id") ?? (isCloudMode ? "longanhuan_v3.1" : "af_alloy");
        var fallbackName = fallback.String("name") ?? fallbackId;
        var next = config;
        foreach (var channel in affected)
        {
            var options = next.Channel(channel);
            next = next.WithChannel(channel, options with
            {
                TtsVoice = options.TtsVoice == id ? fallbackId : options.TtsVoice,
                TtsVoiceAlt = options.TtsVoiceAlt == id ? fallbackId : options.TtsVoiceAlt
            });
        }
        Apply(next);
        Toast("info", $"已删除声线，受影响通道已自动切回「{fallbackName}」。");
    }

    private async Task PreviewVoiceAsync(JsonElement payload)
    {
        var voiceId = payload.String("voice_id");
        if (string.IsNullOrWhiteSpace(voiceId)) throw new ArgumentException("请选择要试听的声线。");
        var text = payload.String("text") ?? "你好，这是 VoiceBridge 声线试听。Hello, this is a voice preview.";
        var wav = await bridge.TestTtsAsync(config, new { text, voice = voiceId, speed = config.Speak.TtsSpeed }, stopping.Token);
        var target = listenDevice ?? AudioDeviceManager.DefaultPhysical(devices.Outputs)
            ?? throw new InvalidOperationException("未检测到可用的耳机或扬声器用于试听。");
        await monitorPlayback.PlayAsync(wav, target.Id);
    }
}
