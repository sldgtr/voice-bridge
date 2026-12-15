using System.Runtime.InteropServices;
using System.Text.Json;

namespace VoiceBridge.Client;

internal sealed partial class AppController
{
    private sealed record PendingRequest(TranscriptItem Item, bool Tts, bool SimpleTranscript)
    {
        public DateTimeOffset LastActivity { get; set; } = DateTimeOffset.UtcNow;
        public long AsrSession { get; set; }
        public bool ApprovedSpeech { get; init; }
        public bool PlaybackStarted { get; set; }
        public bool DrainingAudio { get; set; }
        public bool MonitorStream { get; set; }
        public int SampleRate { get; set; }
        public int Channels { get; set; }
    }
    private readonly Dictionary<string, PendingRequest> requests = new(StringComparer.Ordinal);
    private readonly Queue<TranscriptItem> recent = new();
    private bool previouslyConnected;
    private string? serverMode;
    private bool explicitServerMode;
    private int voicesRevision;

    private async Task ShareInfoAsync(JsonElement options, bool copy)
    {
        var local = LocalServerConfig();
        var data = await bridge.GetJsonAsync(local, "/api/v1/connect-info", stopping.Token);
        if (disposed) return;
        var publicWs = config.Extra is not null && config.Extra.TryGetValue("public_ws", out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (!string.IsNullOrWhiteSpace(publicWs))
        {
            var token = data.String("token") ?? ConnectionAddress.ReadToken(local);
            if (token.Length == 0) throw new InvalidOperationException("本机服务端未返回可分享的 Token。");
            var encoded = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new
                { ws = publicWs, token, name = "VoiceBridge" })).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var fields = data.EnumerateObject().ToDictionary(x => x.Name, x => x.Value);
            fields["public_ws"] = JsonSerializer.SerializeToElement(publicWs);
            fields["share_code"] = JsonSerializer.SerializeToElement("vb1://" + encoded);
            data = JsonSerializer.SerializeToElement(fields);
        }
        Emit("share_info", data, false);
        if (!copy) return;
        var code = options.Bool("lan") == true ? data.String("lan_share_code") ?? data.String("share_code")
            : data.String("share_code") ?? data.String("lan_share_code");
        if (string.IsNullOrWhiteSpace(code)) throw new InvalidOperationException("本机服务端未返回连接码。");
        Clipboard.SetText(code);
        Toast("success", "连接码已复制。");
    }

    private ClientConfig LocalServerConfig() =>
        config.ServerWsUrl.Length > 0 && ConnectionAddress.Parse(config.ServerWsUrl).IsLoopback
            ? config : config with { ServerWsUrl = "ws://127.0.0.1:18100/ws/bridge", Token = "" };

    private void ConnectionChanged(ConnectionState next)
    {
        if (!ReferenceEquals(next, bridge.State)) return;
        if (next.State != "connected")
        {
            previousServerStatusPatch = null;
            ResetServerMode();
            engines = EmptyObject;
            connectedClients = vulkanQueueDepth = 0;
            if (previouslyConnected)
            {
                Interrupt("speak", "服务端连接已断开。");
                Interrupt("listen", "服务端连接已断开。");
            }
        }
        var newlyConnected = !previouslyConnected && next.State == "connected";
        previouslyConnected = next.State == "connected";
        Emit("state_patch", new { connection = ConnectionForUi(next), server_engines = engines, engine_mode = serverMode });
        RebindAudio();
        PublishRuntime();
        if (newlyConnected)
        {
            _ = ReadVoicesAsync(config);
            _ = ReadHealthModeAsync(config, bridge.SessionId);
        }
        if (next.State is "auth_failed" or "disconnected") _ = TryLocalTokenAsync();
    }

    private async Task TryLocalTokenAsync()
    {
        if (readingLocalToken || Environment.TickCount64 - lastLocalTokenAttempt < 5000
            || config.ServerWsUrl.Length == 0 || ConnectionAddress.ReadToken(config).Length != 0
            || !ConnectionAddress.Parse(config.ServerWsUrl).IsLoopback) return;
        readingLocalToken = true;
        lastLocalTokenAttempt = Environment.TickCount64;
        var before = config;
        try
        {
            var data = await bridge.GetJsonAsync(before, "/api/v1/connect-info", stopping.Token);
            var token = data.String("token");
            if (!disposed && config.ServerWsUrl == before.ServerWsUrl && config.Token == before.Token
                && !string.IsNullOrWhiteSpace(token))
                Apply(config with { Token = token });
        }
        catch (Exception error) when (error is HttpRequestException or UnauthorizedAccessException or OperationCanceledException
            or JsonException) { }
        catch (Exception error) { ReportUiError(error); }
        finally { readingLocalToken = false; }
    }

    private async Task ReadVoicesAsync(ClientConfig requested)
    {
        try { await RefreshVoicesAsync(requested); }
        catch (Exception error) when (error is HttpRequestException or UnauthorizedAccessException or OperationCanceledException
            or JsonException or InvalidDataException) { }
    }

    private async Task RefreshVoicesAsync(ClientConfig requested)
    {
        var revision = ++voicesRevision;
        var data = await bridge.GetJsonAsync(requested, "/api/v1/voices", stopping.Token);
        if (!IsCurrentServer(requested) || revision != voicesRevision) return;
        var list = data.ValueKind == JsonValueKind.Array ? data : data.Property("voices");
        if (list.ValueKind != JsonValueKind.Array) throw new InvalidDataException("服务端返回的音色列表无效。");
        voices = list;
        Emit("state_patch", new { voices });
    }

    private async Task ReadHealthModeAsync(ClientConfig requested, long session)
    {
        try
        {
            var health = await bridge.GetJsonAsync(requested, "/api/v1/health", stopping.Token);
            if (!IsCurrentServer(requested) || session == 0 || session != bridge.SessionId || explicitServerMode)
                return;
            if (UpdateModeFromStatus(health, ReadEngines(health)))
                Emit("state_patch", new { engine_mode = serverMode });
        }
        catch (Exception error) when (error is HttpRequestException or UnauthorizedAccessException or OperationCanceledException
            or JsonException) { }
    }

    private static JsonElement ReadEngines(JsonElement status) =>
        status.Property("engines") is { ValueKind: JsonValueKind.Object } reported
            ? reported : status.Property("server_engines");

    private bool UpdateModeFromStatus(JsonElement status, JsonElement reportedEngines)
    {
        var mode = status.String("engine_mode") ?? reportedEngines.String("engine_mode");
        if (mode is "cloud_bailian" or "local_offline") return SetServerMode(mode);
        return !explicitServerMode && reportedEngines.Property("cloud_asr").ValueKind != JsonValueKind.Undefined
            && SetServerMode("cloud_bailian", explicitMode: false);
    }

    private void ResetServerMode()
    {
        serverMode = null;
        isCloudMode = false;
        explicitServerMode = false;
    }

    private bool SetServerMode(string mode, bool explicitMode = true)
    {
        if (mode is not ("cloud_bailian" or "local_offline")) return false;
        explicitServerMode |= explicitMode;
        if (serverMode == mode) return false;
        var wasCloud = isCloudMode;
        serverMode = mode;
        isCloudMode = mode == "cloud_bailian";
        if (wasCloud && !isCloudMode)
        {
            microphone.Configure(config);
            listener.Configure(config);
        }
        return true;
    }

    private int ChannelGeneration(string channel) =>
        channel == "speak" ? Volatile.Read(ref speakGeneration) : Volatile.Read(ref listenGeneration);

    private bool ChannelAcceptsAudio(string channel, int generation) =>
        config.MasterEnabled && config.Channel(channel).Enabled && generation == ChannelGeneration(channel);

    private void ScheduleSegment(string channel, short[] pcm, bool streamed)
    {
        var generation = ChannelGeneration(channel);
        var session = bridge.SessionId;
        Dispatch(() =>
        {
            if (!ChannelAcceptsAudio(channel, generation)) return;
            if (channel == "listen" && listenSamples.Add(pcm)) PublishRuntime();
            if (streamed || session == 0 || session != bridge.SessionId) return;
            var options = config.Channel(channel);
            var item = new TranscriptItem(Guid.NewGuid().ToString(), channel);
            if (!bridge.TrySend(new
            {
                type = "speech_segment", req_id = item.ReqId, channel, mode = options.Mode,
                src_lang = options.SrcLang, trg_lang = options.TrgLang, auto_pair = options.AutoPair,
                asr_model = options.AsrModel, translate_enabled = options.TranslateEnabled,
                tts_enabled = options.TtsEnabled, tts_voice = options.TtsVoice, tts_voice_alt = options.TtsVoiceAlt,
                tts_speed = options.TtsSpeed, stream_tts = isCloudMode,
                sample_rate = SpeechSegmenter.SampleRate, audio_format = "wav_base64",
                audio_b64 = Convert.ToBase64String(AudioPlaybackEngine.EncodeWav(pcm))
            }, session))
            {
                Toast("warn", "语音段发送失败。请检查服务器连接和等待队列。");
                return;
            }
            Track(item, options);
        });
    }

    private void ScheduleAsrStream(string channel, SpeechStreamEvent stream)
    {
        var generation = ChannelGeneration(channel);
        var session = bridge.SessionId;
        Dispatch(() =>
        {
            if (session == 0 || session != bridge.SessionId || generation != ChannelGeneration(channel)) return;
            var id = stream.Id;
            if (stream.Phase == SpeechStreamPhase.Started)
            {
                if (!isCloudMode || !ChannelAcceptsAudio(channel, generation)) return;
                var options = config.Channel(channel);
                if (!bridge.TrySend(new
                {
                    type = "asr_stream_start", req_id = id, channel, mode = options.Mode,
                    src_lang = options.SrcLang, trg_lang = options.TrgLang, auto_pair = options.AutoPair,
                    asr_model = options.AsrModel, translate_enabled = options.TranslateEnabled,
                    tts_enabled = options.TtsEnabled, tts_voice = options.TtsVoice, tts_voice_alt = options.TtsVoiceAlt,
                    tts_speed = options.TtsSpeed, stream_tts = true, sample_rate = SpeechSegmenter.SampleRate,
                    channels = 1, audio_format = "pcm_s16le"
                }, session))
                {
                    Toast("warn", "无法开始发送语音流，请检查服务器连接和等待队列。");
                    return;
                }
                Track(new TranscriptItem(id, channel), options).AsrSession = session;
            }
            if (!requests.TryGetValue(id, out var pending) || pending.AsrSession != session) return;
            if (stream.Phase == SpeechStreamPhase.Cancelled)
            {
                CancelAsr(pending);
                requests.Remove(id);
                if (recent.Contains(pending.Item))
                {
                    pending.Item.Status = "cancelled";
                    PublishTranscript(pending.Item);
                }
                return;
            }

            var sent = stream.Pcm.Length == 0 || bridge.TrySend(new
            {
                type = "asr_stream_chunk", req_id = id, channel,
                pcm_b64 = Convert.ToBase64String(MemoryMarshal.AsBytes(stream.Pcm.AsSpan()))
            }, session);
            if (sent && stream.Phase == SpeechStreamPhase.Ended)
            {
                sent = bridge.TrySend(new { type = "asr_stream_end", req_id = id, channel }, session);
                if (sent) pending.AsrSession = 0;
            }
            if (!sent)
            {
                CancelAsr(pending);
                requests.Remove(id);
                if (recent.Contains(pending.Item))
                {
                    pending.Item.Status = "error";
                    pending.Item.Error = "语音流发送中断。";
                    PublishTranscript(pending.Item);
                }
                Toast("warn", "语音流发送中断，请检查服务器连接和等待队列。");
            }
        });
    }

    private void CancelAsr(PendingRequest pending)
    {
        if (pending.AsrSession == 0) return;
        bridge.TrySend(new
        {
            type = "asr_stream_cancel", req_id = pending.Item.ReqId, channel = pending.Item.Channel
        }, pending.AsrSession, streamCancel: true);
        pending.AsrSession = 0;
    }

    private void SendManual(string text, bool approved = false, string? targetLanguage = null)
    {
        text = text.Trim();
        if (text.Length == 0 || text.Length > 10000) throw new ArgumentException("请输入 1 至 10000 个字符。");
        var options = config.Speak;
        if (approved)
        {
            var language = string.IsNullOrWhiteSpace(targetLanguage) ? options.TrgLang : targetLanguage.Trim();
            options = options with { SrcLang = language, TrgLang = language, TranslateEnabled = false, TtsEnabled = true };
        }
        var item = new TranscriptItem(Guid.NewGuid().ToString(), "speak")
        {
            SrcText = text, SrcLang = options.SrcLang, TrgLang = options.TrgLang
        };
        if (!bridge.TrySend(new
        {
            type = "text_speak", req_id = item.ReqId, channel = "speak", text,
            src_lang = options.SrcLang, trg_lang = options.TrgLang,
            translate_enabled = options.TranslateEnabled, tts_enabled = options.TtsEnabled,
            tts_voice = options.TtsVoice, tts_speed = options.TtsSpeed, stream_tts = isCloudMode,
            skip_copilot_guard = approved
        })) throw new InvalidOperationException("服务器未连接或等待队列已满，无法发出这段文字。");
        if (!options.TranslateEnabled && !options.TtsEnabled) item.Status = "translated";
        else Track(item, options, approved);
        PublishTranscript(item);
    }

    private PendingRequest Track(TranscriptItem item, ChannelConfig options, bool approved = false) =>
        requests[item.ReqId] = new PendingRequest(item, options.TtsEnabled, !options.TranslateEnabled)
        { ApprovedSpeech = approved };

    private void ReceiveStage(JsonElement message)
    {
        var type = message.String("type");
        if (type is "server_status" or "health")
        {
            var status = ReadEngines(message);
            if (status.ValueKind == JsonValueKind.Object) engines = status;
            var modeChanged = UpdateModeFromStatus(message, status);
            connectedClients = message.Int("connected_clients") ?? 0;
            vulkanQueueDepth = message.Int("vulkan_queue_depth") ?? 0;
            var serverStatusPatch = new { server_engines = engines, engine_mode = serverMode,
                connected_clients = connectedClients, vulkan_queue_depth = vulkanQueueDepth };
            var serializedServerStatusPatch = JsonSerializer.Serialize(serverStatusPatch, BridgeJson.Options);
            if (serializedServerStatusPatch != previousServerStatusPatch)
            {
                previousServerStatusPatch = serializedServerStatusPatch;
                Emit("state_patch", serverStatusPatch);
            }
            PublishRuntime();
            if (modeChanged) _ = ReadVoicesAsync(config);
            return;
        }
        if (type is "copilot_suggestions" or "copilot_risk" or "copilot_intercept")
        {
            if (type == "copilot_intercept" && message.String("req_id") is { } blockedId
                && requests.Remove(blockedId, out var blocked))
            {
                CancelTts(blocked);
                blocked.Item.Status = "translated";
                PublishTranscript(blocked.Item);
            }
            Emit(type, message, false);
            return;
        }
        if (type is not ("stage_asr_partial" or "stage_asr" or "stage_translate" or "stage_tts"
            or "stage_tts_chunk" or "stage_skipped" or "stage_error")) return;
        var requestId = message.String("req_id");
        if (requestId is null)
        {
            if (type == "stage_error") Toast("error", message.String("message") ?? "服务端报告了协议错误。");
            return;
        }
        if (!requests.TryGetValue(requestId, out var pending) || message.String("channel") != pending.Item.Channel) return;
        pending.LastActivity = DateTimeOffset.UtcNow;
        var item = pending.Item;
        var elapsed = message.Int("elapsed_ms");
        switch (type)
        {
            case "stage_asr_partial":
                if (item.Status is not ("asr" or "asr_partial")) break;
                item.Status = "asr_partial";
                item.SrcText = message.String("text") ?? "";
                item.SrcLang = message.String("detected_lang") ?? item.SrcLang;
                PublishTranscript(item);
                break;
            case "stage_asr":
                item.Status = "asr";
                item.SrcText = message.String("text") ?? "";
                item.SrcLang = message.String("detected_lang") ?? item.SrcLang;
                if (elapsed is not null) item.ElapsedMs["asr"] = elapsed.Value;
                PublishTranscript(item);
                if (pending.SimpleTranscript && !pending.Tts)
                {
                    item.Status = "translated";
                    PublishTranscript(item);
                    requests.Remove(requestId);
                }
                break;
            case "stage_translate":
                item.SrcText = message.String("src_text") ?? item.SrcText;
                item.TrgText = message.String("trg_text") ?? "";
                item.SrcLang = message.String("src_lang") ?? item.SrcLang;
                item.TrgLang = message.String("trg_lang") ?? item.TrgLang;
                item.Status = "translated";
                if (elapsed is not null) item.ElapsedMs["translate"] = elapsed.Value;
                PublishTranscript(item);
                if (!pending.Tts) requests.Remove(requestId);
                break;
            case "stage_tts":
                if (pending.PlaybackStarted) break;
                pending.PlaybackStarted = true;
                pending.DrainingAudio = true;
                if (elapsed is not null) item.ElapsedMs["tts"] = elapsed.Value;
                _ = PlayStageAsync(pending, message);
                break;
            case "stage_tts_chunk":
                ReceiveTtsChunk(pending, message);
                break;
            case "stage_skipped":
                requests.Remove(requestId);
                CancelTts(pending);
                item.Status = "error";
                item.Error = message.String("reason") == "empty_or_hallucination"
                    ? "已跳过空白或疑似误识别的语音。" : "服务端跳过了此语音段。 " + message.String("reason");
                PublishTranscript(item);
                break;
            case "stage_error":
                requests.Remove(requestId);
                CancelTts(pending);
                item.Status = "error";
                item.Error = message.String("message") ?? "服务端处理失败。";
                PublishTranscript(item);
                Toast(message.Bool("recoverable") == true ? "warn" : "error", item.Error);
                break;
        }
    }

    private AudioPlaybackEngine PlaybackFor(string channel) => channel == "speak" ? speakPlayback : listenPlayback;

    private void ReceiveTtsChunk(PendingRequest pending, JsonElement message)
    {
        var item = pending.Item;
        var id = item.ReqId;
        var playback = PlaybackFor(item.Channel);
        Task? play = null;
        try
        {
            if (pending.DrainingAudio) return;
            if (!pending.ApprovedSpeech && !config.Channel(item.Channel).TtsEnabled)
            {
                requests.Remove(id);
                CancelTts(pending);
                item.Status = "translated";
                PublishTranscript(item);
                return;
            }

            var final = message.Bool("is_final") == true;
            var encoded = message.String("audio_b64") ?? message.String("pcm_s16le_base64") ?? "";
            var pcm = Convert.FromBase64String(encoded);
            var rate = message.Int("sample_rate") ?? pending.SampleRate;
            var channels = message.Int("channels") ?? (pending.PlaybackStarted ? pending.Channels : 1);
            if (!pending.PlaybackStarted)
            {
                if (rate <= 0 || channels <= 0) throw new InvalidDataException("服务端返回的流式音频格式无效。");
                var target = TargetDevice(item.Channel);
                item.TargetDeviceName = target.Name;
                play = playback.StartStream(id, target.Id, rate, channels);
                pending.PlaybackStarted = true;
                pending.SampleRate = rate;
                pending.Channels = channels;
                if (item.Channel == "speak" && config.SpeakMonitorLocal && config.SpeakMonitorVolume > 0
                    && listenDevice is { } monitor && monitor.Id != target.Id)
                {
                    pending.MonitorStream = true;
                    _ = ObserveMonitorStreamAsync(monitorPlayback.StartStream(id, monitor.Id, rate, channels,
                        (float)config.SpeakMonitorVolume));
                }
            }
            else if (rate != pending.SampleRate || channels != pending.Channels)
                throw new InvalidDataException("服务端在播放中切换了流式音频格式。");

            if (!item.ElapsedMs.ContainsKey("tts") && message.Int("elapsed_ms") is { } elapsed)
                item.ElapsedMs["tts"] = elapsed;
            pending.DrainingAudio = playback.PushStreamChunk(id, pcm, final) && final;
            if (pending.MonitorStream)
            {
                try { monitorPlayback.PushStreamChunk(id, pcm, final); }
                catch (Exception error)
                {
                    pending.MonitorStream = false;
                    monitorPlayback.CancelStream(id);
                    Toast("warn", "本地返听失败。 " + error.Message);
                }
            }
        }
        catch (Exception error)
        {
            requests.Remove(id);
            CancelTts(pending);
            SetTtsFailure(item, error);
        }
        finally
        {
            if (play is not null) _ = CompleteStreamPlaybackAsync(item, play);
        }
    }

    private async Task CompleteStreamPlaybackAsync(TranscriptItem item, Task play)
    {
        try
        {
            await play;
            if (disposed || !requests.ContainsKey(item.ReqId)) return;
            item.Status = "spoken";
            item.TtsPlayed = true;
            PublishTranscript(item);
            SetPlaybackError(item.Channel, null);
        }
        catch (OperationCanceledException)
        {
            monitorPlayback.CancelStream(item.ReqId);
            if (disposed || !requests.ContainsKey(item.ReqId)) return;
            item.Status = "translated";
            PublishTranscript(item);
        }
        catch (Exception error)
        {
            if (!disposed && requests.ContainsKey(item.ReqId))
            {
                monitorPlayback.CancelStream(item.ReqId);
                SetTtsFailure(item, error);
            }
        }
        finally { requests.Remove(item.ReqId); }
    }

    private async Task ObserveMonitorStreamAsync(Task play)
    {
        try { await play; }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!disposed) Toast("warn", "本地返听失败。 " + error.Message); }
    }

    private void CancelTts(PendingRequest pending)
    {
        if (!pending.PlaybackStarted || pending.SampleRate == 0) return;
        var item = pending.Item;
        PlaybackFor(item.Channel).CancelStream(item.ReqId);
        if (pending.MonitorStream) monitorPlayback.CancelStream(item.ReqId);
    }

    private void SetTtsFailure(TranscriptItem item, Exception error)
    {
        item.Status = "error";
        item.Error = error.Message;
        PublishTranscript(item);
        SetPlaybackError(item.Channel, error.Message);
    }

    private async Task PlayStageAsync(PendingRequest pending, JsonElement message)
    {
        var item = pending.Item;
        var channel = item.Channel;
        try
        {
            if (!pending.ApprovedSpeech && !config.Channel(channel).TtsEnabled)
            {
                item.Status = "translated";
                PublishTranscript(item);
                return;
            }
            if (message.String("audio_format") != "wav_base64" || message.String("audio_b64") is not { Length: > 0 } audio)
                throw new InvalidDataException("服务端返回的合成音频无效。");
            var device = TargetDevice(channel);
            item.TargetDeviceName = device.Name;
            await PlayAsync(channel, Convert.FromBase64String(audio), device);
            if (disposed || !requests.ContainsKey(item.ReqId)) return;
            item.Status = "spoken";
            item.TtsPlayed = true;
            PublishTranscript(item);
        }
        catch (OperationCanceledException)
        {
            if (!disposed && requests.ContainsKey(item.ReqId))
            {
                item.Status = "translated";
                PublishTranscript(item);
            }
        }
        catch (Exception error)
        {
            if (disposed || !requests.ContainsKey(item.ReqId)) return;
            SetTtsFailure(item, error);
        }
        finally { requests.Remove(item.ReqId); }
    }

    private void Interrupt(string channel, string reason)
    {
        if (channel == "speak")
        {
            Interlocked.Increment(ref speakGeneration);
            speakPlayback.Stop();
            monitorPlayback.Stop();
        }
        else
        {
            Interlocked.Increment(ref listenGeneration);
            listenPlayback.Stop();
        }
        foreach (var (id, pending) in requests.ToArray())
        {
            if (pending.Item.Channel != channel) continue;
            requests.Remove(id);
            CancelAsr(pending);
            if (!recent.Contains(pending.Item)) continue;
            pending.Item.Status = "error";
            pending.Item.Error = reason;
            PublishTranscript(pending.Item);
        }
    }

    private void PublishTranscript(TranscriptItem item)
    {
        if (!recent.Contains(item)) recent.Enqueue(item);
        while (recent.Count > 60) recent.Dequeue();
        Emit("transcript_item", item);
    }

    private void ExpireRequests()
    {
        var oldest = DateTimeOffset.UtcNow.AddMinutes(-2);
        foreach (var pending in requests.Values.Where(x => !x.DrainingAudio && x.LastActivity < oldest).ToArray())
        {
            requests.Remove(pending.Item.ReqId);
            CancelAsr(pending);
            CancelTts(pending);
            pending.Item.Status = "error";
            pending.Item.Error = "服务端处理超时。";
            PublishTranscript(pending.Item);
        }
    }
}
