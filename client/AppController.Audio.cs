using System.Text.Json;

namespace VoiceBridge.Client;

internal sealed partial class AppController
{
    private ClientConfig BindDevices(ClientConfig requested, ClientConfig previous)
    {
        static (string Id, string Name) Bind(AudioDevice[] list, string id, string name, string oldId,
            string oldName, AudioDevice? fallback)
        {
            if (id != oldId && name == oldName)
                name = list.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.Name ?? "";
            var resolved = id.Length == 0 && name.Length == 0 ? fallback : AudioDeviceManager.Resolve(list, id, name);
            return resolved is null ? (id, name) : (resolved.Id, resolved.Name);
        }

        var mic = requested.GlobalMicTakeover
            ? (Id: previous.MicDeviceId, Name: previous.MicDeviceName)
            : Bind(devices.Inputs, requested.MicDeviceId, requested.MicDeviceName, previous.MicDeviceId,
                previous.MicDeviceName, AudioDeviceManager.DefaultPhysical(devices.Inputs));
        var speak = Bind(devices.Outputs, requested.Speak.OutputDeviceId, requested.Speak.OutputDeviceName,
            previous.Speak.OutputDeviceId, previous.Speak.OutputDeviceName, devices.CableInput);
        var listen = Bind(devices.Outputs, requested.Listen.OutputDeviceId, requested.Listen.OutputDeviceName,
            previous.Listen.OutputDeviceId, previous.Listen.OutputDeviceName, AudioDeviceManager.DefaultPhysical(devices.Outputs));
        return requested with
        {
            MicDeviceId = mic.Id, MicDeviceName = mic.Name,
            Speak = requested.Speak with { OutputDeviceId = speak.Id, OutputDeviceName = speak.Name },
            Listen = requested.Listen with { OutputDeviceId = listen.Id, OutputDeviceName = listen.Name }
        };
    }

    private async Task RefreshAsync(bool force)
    {
        if (disposed) return;
        if (refreshing)
        {
            if (force) Toast("info", "正在刷新音频设备。");
            return;
        }
        refreshing = true;
        var routingRevision = audioRoutingRevision;
        var scanApps = force || Environment.TickCount64 - lastProcessScan >= 3000;
        var names = config.ListenProcesses;
        try
        {
            var snapshot = await Task.Run(AudioDeviceManager.Enumerate);
            var scanned = scanApps ? await Task.Run(() => ProcessAudioEnumerator.Enumerate(names)) : null;
            if (disposed) return;
            if (routingRevision == audioRoutingRevision)
            {
                devices = snapshot;
            }
            if (scanned is not null)
            {
                processes = scanned;
                lastProcessScan = Environment.TickCount64;
            }
            censusError = null;
            var bound = BindDevices(config, config);
            var resolvedChanged = bound.MicDeviceId != config.MicDeviceId || bound.MicDeviceName != config.MicDeviceName
                || bound.Speak.OutputDeviceId != config.Speak.OutputDeviceId || bound.Speak.OutputDeviceName != config.Speak.OutputDeviceName
                || bound.Listen.OutputDeviceId != config.Listen.OutputDeviceId || bound.Listen.OutputDeviceName != config.Listen.OutputDeviceName;
            if (resolvedChanged)
            {
                try { Apply(bound); }
                catch (Exception error)
                {
                    config = bound;
                    configError = "无法保存设备绑定。 " + error.Message;
                    Emit("state_patch", new { config = UiConfig() });
                }
            }
            RebindAudio();
            var devicePatch = new { devices = devices.ForUi(), audio_apps = processes.Apps, vbcable = CableState() };
            var serializedDevicePatch = JsonSerializer.Serialize(devicePatch, BridgeJson.Options);
            if (force || serializedDevicePatch != previousDevicePatch)
            {
                previousDevicePatch = serializedDevicePatch;
                Emit("state_patch", devicePatch);
            }
            PublishRuntime();
        }
        catch (Exception error)
        {
            censusError = error.Message;
            PublishRuntime();
        }
        finally { refreshing = false; }
    }

    private void RebindAudio()
    {
        var mic = SystemAudioRouting.ResolveCaptureMicrophone(devices, config);
        var speak = config.GlobalMicTakeover ? devices.CableInput
            : AudioDeviceManager.Resolve(devices.Outputs, config.Speak.OutputDeviceId, config.Speak.OutputDeviceName);
        var listen = AudioDeviceManager.Resolve(devices.Outputs, config.Listen.OutputDeviceId, config.Listen.OutputDeviceName);
        if (mic?.Id != micDevice?.Id) micError = null;
        if (speak?.Id != speakDevice?.Id)
        {
            speakPlayback.Stop();
            playbackSpeakError = null;
        }
        if (listen?.Id != listenDevice?.Id)
        {
            listenPlayback.Stop();
            monitorPlayback.Stop();
            playbackListenError = null;
        }
        (micDevice, speakDevice, listenDevice) = (mic, speak, listen);
        var connected = bridge.State.State == "connected";
        var canSpeak = started && connected && config.MasterEnabled && config.Speak.Enabled;
        var canListen = started && connected && config.MasterEnabled && config.Listen.Enabled;
        if (!canSpeak) microphone.SetAccepting(false);
        microphone.SetInput(canSpeak && (!config.PttEnabled || pttHeld) ? mic?.Id : null);
        if (microphone.Active) micError = null;
        UpdatePtt();
        var roots = canListen && !config.ListenSystemLoopback
            ? ProcessAudioEnumerator.CaptureRoots(processes, config.ListenProcesses) : Array.Empty<AudioProcess>();
        var endpoint = AudioDeviceManager.DefaultPhysical(devices.Outputs);
        listener.Rebind(canListen, config.ListenSystemLoopback, roots, endpoint?.Id);
        if (listener.Active || !canListen) listenError = null;
    }

    private AudioDevice TargetDevice(string channel) =>
        (channel == "speak" ? speakDevice : listenDevice)
        ?? throw new InvalidOperationException(channel == "speak"
            ? "发声输出声卡离线或未配置。" : "监听输出声卡离线或未配置。");

    private async Task TestOutputAsync(string channel, bool useTts)
    {
        var options = config.Channel(channel);
        var device = TargetDevice(channel);
        try
        {
            byte[] wav;
            if (useTts)
            {
                var text = options.TrgLang == "zh" ? "你好，这里是 VoiceBridge 语音测试。" : "Hello, this is the VoiceBridge audio test.";
                wav = await bridge.TestTtsAsync(config, new { text, voice = options.TtsVoice, speed = options.TtsSpeed }, stopping.Token);
            }
            else wav = AudioPlaybackEngine.TestTone();
            if (disposed) return;
            if (TargetDevice(channel).Id != device.Id) throw new InvalidOperationException("输出声卡已切换，请重新试音。");
            await PlayAsync(channel, wav, device);
            if (!disposed) Toast("success", $"试音已播入 {device.Name}。");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            SetPlaybackError(channel, error.Message);
            throw;
        }
    }

    private async Task PlayAsync(string channel, byte[] wav, AudioDevice target)
    {
        var queue = channel == "speak" ? speakPlayback : listenPlayback;
        var play = queue.PlayAsync(wav, target.Id);
        if (channel == "speak" && config.SpeakMonitorLocal && config.SpeakMonitorVolume > 0 && listenDevice is { } monitor
            && monitor.Id != target.Id)
            _ = PlayMonitorAsync(wav, monitor, (float)config.SpeakMonitorVolume);
        await play;
        SetPlaybackError(channel, null);
    }

    private async Task PlayMonitorAsync(byte[] wav, AudioDevice monitor, float volume)
    {
        try { await monitorPlayback.PlayAsync(wav, monitor.Id, volume); }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!disposed) Toast("warn", "本地返听失败。 " + error.Message); }
    }

    private void SetPlaybackError(string channel, string? error)
    {
        if (disposed) return;
        if (channel == "speak") playbackSpeakError = error;
        else playbackListenError = error;
        PublishRuntime();
    }

    private void PublishMeters()
    {
        if (disposed) return;
        var speak = microphone.Meters;
        var listen = listener.Meters;
        Emit("meters", new
        {
            speak_in = speak.Peak, speak_gate_open = speak.Gate, speak_out = speakPlayback.Peak,
            listen_in = listen.Peak, listen_gate_open = listen.Gate, listen_out = listenPlayback.Peak
        }, false);
        PublishVoiceRecording();
        ExpireRequests();
    }
}
