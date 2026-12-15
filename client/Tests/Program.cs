using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using VoiceBridge.Client;

var tests = new (string Name, Func<Task> Run)[]
{
    ("speech timing, pre-roll, impulse rejection and PTT flush", TestSpeech),
    ("streaming speech start, aligned chunks, endings, cancellations and offline fallback", StreamingAudioTests.Speech),
    ("rolling listen samples, recent phrase stitching and WAV thresholds", StreamingAudioTests.SampleBuffer),
    ("serialized PCM playback, gain, temporary underrun, drain and cancellation", StreamingAudioTests.Playback),
    ("capture resampling and WAV format", TestWave),
    ("device identity, normalization and no fallback to an unrelated device", TestDevices),
    ("global hotkey defaults, collision fallback, and exhausted candidates", TestHotkeys),
    ("system mic takeover uses physical capture and tracks the three default roles", TestMicRouting),
    ("share code, URI escaping, and REST prefix", TestShareCode),
    ("configuration partial updates, UI aliases, and persistence", TestConfig),
    ("process activation parameter layout and non-overlapping trees", TestProcessParameters),
    ("WebSocket authentication, stage receive, REST, RTT and reconnection", TestWebSocket)
};
if (args.Contains("--native")) tests = tests.Append(("real WASAPI process loopback over VB-Cable", TestNativeAudio)).ToArray();
if (args.Contains("--live-server")) tests = tests.Append(("live VoiceBridge server text-to-WAV", TestLiveServer)).ToArray();

if (args.Contains("--webview")) tests = tests.Append(("both real WebView2 pages and JSON-string bridge", WebUiSmoke.RunAsync)).ToArray();

var failed = 0;
foreach (var (name, run) in tests)
{
    try
    {
        await run();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception error)
    {
        failed++;
        Console.Error.WriteLine($"FAIL {name}\n{error}");
    }
}
Console.WriteLine($"{tests.Length - failed}/{tests.Length} checks passed.");
return failed == 0 ? 0 : 1;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static float[] Tone(int milliseconds, float amplitude = 0.2f, int rate = 16000) =>
    Enumerable.Range(0, milliseconds * rate / 1000)
        .Select(i => amplitude * MathF.Sin(2 * MathF.PI * 440 * i / rate)).ToArray();

static Task TestSpeech()
{
    var segments = new List<short[]>();
    var segmenter = new SpeechSegmenter(segments.Add, -38, 700, 15, false);
    segmenter.Push(Tone(20));
    segmenter.Push(new float[16000]);
    Check(segments.Count == 0, "Transient triggered segmentation.");
    segmenter.Push(Tone(280));
    segmenter.Push(new float[16000]);
    Check(segments.Count == 0, "Sub-300 ms speech was emitted.");
    segmenter.Push(Tone(240, 0.005f));
    segmenter.Push(Tone(400));
    segmenter.Push(new float[699 * 16]);
    Check(segments.Count == 0 && segmenter.GateOpen, "Pause ended too early.");
    segmenter.Push(new float[16]);
    Check(segments.Count == 1, "Qualified speech did not emit at the pause boundary.");
    Check(segments[0].Take(1600).Any(x => x is > 80 and < 200), "Quiet 250 ms onset pre-roll was lost.");

    segmenter.Push(Tone(360, 0.035f), extraThresholdDb: 8);
    segmenter.Flush();
    Check(segments.Count == 1, "Echo guard failed to raise the trigger threshold.");
    segmenter.Push(Tone(355));
    segmenter.Flush();
    Check(segments.Count == 2 && !segmenter.GateOpen, "PTT release did not emit the pending utterance.");
    var limited = new SpeechSegmenter(segments.Add, -38, 700, 1, false);
    limited.Push(Tone(2200));
    Check(segments.Count == 4 && segments[2].Length == 16000 && segments[3].Length == 16000,
        "Maximum-length splitting lost continuous speech or exceeded the sample budget.");
    var filtered = new SpeechSegmenter(segments.Add, -38, 700, 15, true);
    filtered.Push(Enumerable.Repeat(0.25f, 16000).ToArray());
    filtered.Flush();
    Check(segments.Count == 4, "High-pass filter failed to remove a DC component.");
    return Task.CompletedTask;
}

static Task TestWave()
{
    var original = Tone(1000, rate: 48000);
    var stereo = new short[original.Length * 2];
    for (var frame = 0; frame < original.Length; frame++)
        stereo[frame * 2] = stereo[frame * 2 + 1] = (short)(original[frame] * 32768);
    var bytes = MemoryMarshal.AsBytes(stereo.AsSpan());
    var samples = new List<float>();
    var converter = new CaptureAudio(new WaveFormat(48000, 16, 2), data => samples.AddRange(data.ToArray()));
    for (var offset = 0; offset < bytes.Length; offset += 1920) converter.Push(bytes.Slice(offset, 1920));
    Check(samples.Count is >= 15996 and <= 16000, "Resampling drifted away from 16 kHz.");
    Check(samples.Max() > 0.15f && samples.Max() < 0.24f, "Resampling or channel downmix changed level substantially.");
    using var stream = new MemoryStream(AudioPlaybackEngine.TestTone());
    using var wav = new WaveFileReader(stream);
    Check(wav.WaveFormat.SampleRate == 16000 && wav.WaveFormat.Channels == 1 && wav.WaveFormat.BitsPerSample == 16,
        "Generated WAV is not 16 kHz mono PCM16.");
    Check(wav.SampleCount == 7680, "The two-note test tone length changed.");
    return Task.CompletedTask;
}

static Task TestDevices()
{
    var headset = new AudioDevice("old", "Headphones (My HECATE G5 Max)", false, false);
    var renamed = new AudioDevice("replacement", "Headphones (2- My HECATE G5 Max)", true, false);
    var other = new AudioDevice("other", "Headphones (My HECATE G3)", true, false);
    Check(AudioDeviceManager.Resolve(new[] { headset, renamed, other }, headset.Id, other.Name) == headset,
        "An exact endpoint ID did not win.");
    Check(AudioDeviceManager.Resolve(new[] { renamed, other }, headset.Id, headset.Name) == renamed,
        "The Windows re-enumeration prefix defeated the fallback.");
    Check(AudioDeviceManager.Resolve(new[] { headset with { Active = false }, renamed }, headset.Id, headset.Name) is null,
        "An offline known endpoint silently drifted.");
    Check(AudioDeviceManager.Resolve(new[] { other }, headset.Id, headset.Name) is null,
        "A similar but different headset was selected.");
    Check(AudioDeviceManager.Resolve(new[] { renamed, renamed with { Id = "conflict" } }, headset.Id, headset.Name) is null,
        "Ambiguous same-model endpoints silently drifted.");
    Check(AudioDeviceManager.IsCable("CABLE Input (VB-Audio Virtual Cable)")
        && AudioDeviceManager.IsCable("CABLE Output (VB-Audio Virtual Cable)"), "Virtual cable labels were missed.");
    return Task.CompletedTask;
}

static Task TestHotkeys()
{
    var config = new ClientConfig();
    Check(config.HotkeySpeak == "Ctrl+Alt+M" && config.HotkeyOverlay == "Ctrl+Alt+L",
        "Fresh config still uses a conflicting shortcut.");
    var attempts = new List<(int Id, uint Modifiers, uint Key)>();
    var bindings = GlobalHotkeyManager.RegisterBindings(config with
    {
        HotkeySpeak = "Ctrl+Shift+M", HotkeyOverlay = "Ctrl+Shift+L"
    }, (id, modifiers, key) =>
    {
        attempts.Add((id, modifiers, key));
        return (id == 1 && key == (uint)Keys.F10) || (id == 2 && key == (uint)Keys.L && modifiers == 0x4003);
    });
    Check(bindings == ("Alt+F10", "Ctrl+Alt+L"), "Legacy collisions did not return the shortcuts actually registered.");
    Check(attempts.Where(x => x.Id == 1).Select(x => (x.Modifiers, x.Key)).SequenceEqual(new[]
    {
        (0x4006u, (uint)Keys.M), (0x4003u, (uint)Keys.M), (0x4001u, (uint)Keys.F10)
    }), "Fallback did not reach the first free candidate in order.");

    bindings = GlobalHotkeyManager.RegisterBindings(config with { HotkeyOverlay = "Alt+F10" },
        (_, _, key) => key == (uint)Keys.F10);
    Check(bindings == ("Ctrl+Shift+F10", "Alt+F10"), "A fallback took over another action's configured shortcut.");

    attempts.Clear();
    bindings = GlobalHotkeyManager.RegisterBindings(config with { HotkeySpeak = "invalid+key" }, (id, modifiers, key) =>
    {
        attempts.Add((id, modifiers, key));
        return false;
    });
    Check(bindings == (null, null) && attempts.Count == 6 && attempts.Distinct().Count() == 6
        && attempts.Contains((1, 0x4006, (uint)Keys.F10)) && attempts.Contains((2, 0x4006, (uint)Keys.F11)),
        "A registration was reported or duplicated after all fallbacks failed.");
    return Task.CompletedTask;
}

static Task TestMicRouting()
{
    var cable = new AudioDevice("virtual", "CABLE Output (VB-Audio)", false, true);
    var primary = new AudioDevice("primary", "Headset mic", true, false);
    var selected = new AudioDevice("selected", "USB mic", false, false);
    var config = new ClientConfig { MicDeviceId = selected.Id, MicDeviceName = selected.Name };
    var devices = new AudioDevices(new[] { cable, primary, selected }, Array.Empty<AudioDevice>());
    Check(SystemAudioRouting.SelectPhysicalMicrophone(devices, config) == primary,
        "Takeover did not record the original Windows default physical microphone.");

    var activeCable = cable with { IsDefault = true, IsConsoleDefault = true, IsCommunicationsDefault = true };
    devices = devices with { Inputs = new[] { activeCable, primary with { IsDefault = false }, selected } };
    Check(SystemAudioRouting.SelectPhysicalMicrophone(devices, config) == selected,
        "The configured physical microphone did not win when VB-Cable was the current default.");
    var unsafeConfig = config with { MicDeviceId = cable.Id, MicDeviceName = selected.Name, PreviousDefaultMicId = cable.Id };
    Check(SystemAudioRouting.ResolveCaptureMicrophone(devices, unsafeConfig) is null
        && SystemAudioRouting.ResolveCaptureMicrophone(devices, unsafeConfig with { GlobalMicTakeover = true }) is null
        && SystemAudioRouting.PreviousMicrophone(devices, unsafeConfig) is null,
        "VB-Cable could be used as the physical capture or restore endpoint.");
    Check(SystemAudioRouting.SelectPhysicalMicrophone(devices, unsafeConfig) is { IsVbcable: false },
        "An old virtual microphone binding could not fall back to physical hardware.");

    var activeConfig = unsafeConfig with { GlobalMicTakeover = true, PreviousDefaultMicId = selected.Id };
    Check(SystemAudioRouting.ResolveCaptureMicrophone(devices, activeConfig) == selected,
        "A settings update could override the physical input lock during takeover.");
    var inactiveMic = selected with { Active = false };
    var offline = devices with { Inputs = new[] { activeCable, primary, inactiveMic } };
    Check(SystemAudioRouting.ResolveCaptureMicrophone(offline, activeConfig) is null
        && SystemAudioRouting.PreviousMicrophone(offline, activeConfig, requireActive: false) == inactiveMic,
        "The disconnected physical mic did not fail closed or retain its display name.");
    var cableOnly = offline with { Inputs = new[] { activeCable } };
    Check(SystemAudioRouting.SelectPhysicalMicrophone(cableOnly, unsafeConfig) is null,
        "Takeover can start with no physical microphone.");
    Check(SystemAudioRouting.IsTakeoverApplied(devices)
        && SystemAudioRouting.CableDefaultRoles(devices).Select(role => (int)role).SequenceEqual(new[] { 0, 1, 2 }),
        "Windows' console, multimedia, and communications roles were not all tracked.");
    var partial = devices with { Inputs = new[] { cable with { IsCommunicationsDefault = true }, primary, selected } };
    Check(!SystemAudioRouting.IsTakeoverApplied(partial)
        && SystemAudioRouting.CableDefaultRoles(partial).SequenceEqual(new[] { Role.Communications }),
        "A partial switch would be shown as active or would overwrite unrelated defaults on restore.");
    return Task.CompletedTask;
}

static Task TestShareCode()
{
    var payload = JsonSerializer.SerializeToUtf8Bytes(new
    {
        ws = "wss://example.com:8443/voice/ws/bridge?extra=yes", token = "token+& 中文", name = "远程算力"
    });
    var urlSafe = Convert.ToBase64String(payload).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    var code = ShareCode.Parse("vb1://" + urlSafe);
    Check(code.Token == "token+& 中文" && code.Name == "远程算力", "Base64url connection data did not round-trip.");
    var config = new ClientConfig { ServerWsUrl = code.Ws.ToString(), Token = code.Token, ClientName = "Client & 1" };
    var socket = ConnectionAddress.ForSocket(config).Query;
    Check(socket.Contains("extra=yes") && socket.Contains("token=token%2B%26%20") && socket.Contains("client_name=Client%20%26%201"),
        "Connection query escaping failed.");
    Check(ConnectionAddress.ForRest(config.ServerWsUrl, "/api/v1/health").ToString() ==
        "https://example.com:8443/voice/api/v1/health", "REST address lost its proxy prefix.");
    Check(ConnectionAddress.Parse("ws://example.com").AbsolutePath == "/ws/bridge", "WS address shorthand lost its route.");
    try { ShareCode.Parse("vb1://xyz"); }
    catch (FormatException) { return Task.CompletedTask; }
    throw new InvalidOperationException("Malformed connection code was accepted.");
}

static Task TestConfig()
{
    var patch = JsonSerializer.SerializeToElement(new
    {
        server_url = "ws://localhost:18100", server_token = "fixture", speak_voice = "af_heart",
        speak_gate_db = -33, speak_pause_ms = 888, listen_gate_db = -44, listen_pause_ms = 777,
        tts_speed = 1.2, highpass_enabled = false, ptt_virtual_key = 165,
        listen_processes = new[] { "Weixin", "Weixin.exe", "Discord.exe" },
        speak = new { tts_enabled = false }, listen_tts_speed = 0.9, overlay_show_source = false,
        global_mic_takeover = true, previous_default_mic_id = "  physical-mic  "
    });
    var updated = ConfigStore.Merge(new ClientConfig(), patch);
    Check(updated.Token == "fixture" && updated.Speak.TtsVoice == "af_heart" && !updated.Speak.TtsEnabled,
        "The flat WebView patch did not merge with nested values.");
    Check(updated.GateThresholdDb == -33 && updated.PauseMs == 888 && updated.ListenGateDb == -44
        && updated.ListenPauseMs == 777 && !updated.HighpassEnabled && updated.PttKey == "0xA5",
        "DSP or PTT fields did not retain their requested values.");
    Check(updated.Speak.TtsSpeed == 1.2 && updated.Listen.TtsSpeed == 0.9 && updated.ListenProcesses.Length == 2,
        "Partial channel settings or process selection were overwritten.");
    Check(new ClientConfig().OverlayShowSource && !updated.OverlayShowSource
        && updated.GlobalMicTakeover && updated.PreviousDefaultMicId == "physical-mic",
        "Overlay or mic takeover settings were lost in snake-case serialization.");
    var path = Path.Combine(Path.GetTempPath(), "voicebridge-config-test-" + Guid.NewGuid().ToString("N") + ".json");
    try
    {
        var store = new ConfigStore(path);
        store.Save(updated);
        var loaded = store.Load();
        Check(loaded.ClientId == updated.ClientId && loaded.Speak.TtsVoice == "af_heart" && loaded.Token == "fixture",
            "Saved configuration did not round-trip.");
        Check(!loaded.OverlayShowSource && loaded.GlobalMicTakeover && loaded.PreviousDefaultMicId == "physical-mic",
            "Saved overlay or mic takeover settings did not round-trip.");
        store.Save(loaded with { MicDeviceId = "physical-mic", MicDeviceName = "Headset" });
        store.Save(new ClientConfig { MicDeviceId = "virtual", OverlayShowSource = false }, preserveMicRouting: true);
        var separateWindow = store.Load();
        Check(separateWindow.GlobalMicTakeover && separateWindow.PreviousDefaultMicId == "physical-mic"
            && separateWindow.MicDeviceId == "physical-mic" && separateWindow.MicDeviceName == "Headset"
            && !separateWindow.OverlayShowSource, "A settings write overwrote the recovery record or physical input lock.");
        File.WriteAllText(path, "{\"hotkey_speak\":\"Ctrl+Shift+M\",\"hotkey_overlay\":\"Ctrl+Shift+L\"}");
        var legacy = store.Load();
        Check(legacy.OverlayShowSource && !legacy.GlobalMicTakeover && legacy.PreviousDefaultMicId.Length == 0
            && legacy.HotkeySpeak == "Ctrl+Shift+M" && legacy.HotkeyOverlay == "Ctrl+Shift+L",
            "Legacy config did not get the new defaults while retaining its configured shortcuts.");
    }
    finally { File.Delete(path); }
    return Task.CompletedTask;
}

static Task TestProcessParameters()
{
    var parameters = ProcessLoopbackCapture.ActivationParameters.ForProcess(1234);
    var variant = new ProcessLoopbackCapture.BlobVariant(new IntPtr(0x1234));
    Check(parameters.ActivationType == 1 && parameters.TargetProcessId == 1234 && parameters.LoopbackMode == 0,
        "Activation parameters don't request the target process tree.");
    Check(Marshal.SizeOf<ProcessLoopbackCapture.ActivationParameters>() == 12,
        "AUDIOCLIENT_ACTIVATION_PARAMS must be 12 bytes.");
    Check(variant.VarType == 65 && variant.Size == 12 && variant.Data == new IntPtr(0x1234)
        && Marshal.OffsetOf<ProcessLoopbackCapture.BlobVariant>("Size").ToInt32() == 8
        && Marshal.OffsetOf<ProcessLoopbackCapture.BlobVariant>("Data").ToInt32() == (IntPtr.Size == 8 ? 16 : 12),
        "PROPVARIANT is not an aligned VT_BLOB.");
    var snapshot = new ProcessAudioSnapshot(Array.Empty<AudioApp>(), new()
    {
        [1] = new AudioProcess(1, 0, "Discord.exe", 1),
        [2] = new AudioProcess(2, 1, "Discord.exe", 2),
        [3] = new AudioProcess(3, 0, "Discord.exe", 2),
        [4] = new AudioProcess(4, 2, "QQ.exe", 3)
    });
    var roots = ProcessAudioEnumerator.CaptureRoots(snapshot, new[] { "Discord.exe", "QQ.exe" });
    Check(roots.Select(x => x.Pid).OrderBy(x => x).SequenceEqual(new[] { 1, 3 }),
        "Overlapping process trees would duplicate audible samples.");
    return Task.CompletedTask;
}

static async Task TestWebSocket()
{
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    await using var app = builder.Build();
    app.UseWebSockets();
    var connections = 0;
    string? receivedText = null;
    app.Map("/ws/bridge", async (HttpContext context) =>
    {
        if (context.Request.Query["token"] != "test + token")
        {
            context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
            return;
        }
        Check(context.Request.Query["client_id"] == "fixture-client"
            && context.Request.Query["client_name"] == "Fixture & Client", "Client identity was lost in the handshake.");
        var sequence = Interlocked.Increment(ref connections);
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await Write(new { type = "server_status", engines = new { }, connected_clients = 1, vulkan_queue_depth = 0 });
        var buffer = new byte[4096];
        while (socket.State == WebSocketState.Open)
        {
            var packet = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), context.RequestAborted);
            if (packet.MessageType == WebSocketMessageType.Close) break;
            using var json = JsonDocument.Parse(buffer.AsMemory(0, packet.Count));
            var message = json.RootElement;
            if (message.String("type") == "text_speak")
            {
                receivedText = message.String("text");
                var req = message.String("req_id");
                await Write(new { type = "stage_asr", req_id = req, channel = "speak", text = receivedText });
            }
            if (message.String("type") != "ping") continue;
            await Write(new { type = "pong", ts = message.Property("ts"), server_ts = 123L });
            if (sequence == 1)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "fixture reconnect", context.RequestAborted);
                break;
            }
        }
        Task Write(object value) => socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(value)),
            WebSocketMessageType.Text, true, context.RequestAborted);
    });
    app.MapGet("/api/v1/health", (HttpContext context) => context.Request.Headers.Authorization == "Bearer test + token"
        ? Results.Json(new { ok = true }) : Results.Unauthorized());
    app.MapPost("/api/v1/tts/test", (HttpContext context) => context.Request.Headers.Authorization == "Bearer test + token"
        ? Results.Bytes(AudioPlaybackEngine.TestTone(), "audio/wav") : Results.Unauthorized());
    Func<HttpContext, Task<IResult>> echoAuthorizedJson = EchoAuthorizedJson;
    app.MapMethods("/api/v1/cloud-config", new[] { "PUT" }, echoAuthorizedJson);
    app.MapPost("/api/v1/cloud-config/test", echoAuthorizedJson);
    app.MapMethods("/api/v1/memory/loops/42", new[] { "PATCH" }, echoAuthorizedJson);
    app.MapDelete("/api/v1/voices/fixture", (HttpContext context) =>
        context.Request.Headers.Authorization == "Bearer test + token" ? Results.NoContent() : Results.Unauthorized());

    static async Task<IResult> EchoAuthorizedJson(HttpContext context)
    {
        if (context.Request.Headers.Authorization != "Bearer test + token") return Results.Unauthorized();
        using var data = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        return Results.Json(data.RootElement.Clone());
    }
    await app.StartAsync();
    var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    using var bridge = new BridgeWsClient();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(16));
    var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var reconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var rejected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var timed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var asr = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var statusCount = 0;
    bridge.StateChanged += state =>
    {
        if (state.State == "auth_failed") rejected.TrySetResult(true);
        if (state.RttMs is { } rtt) timed.TrySetResult(rtt);
    };
    bridge.MessageReceived += stage =>
    {
        if (stage.String("type") == "stage_asr") asr.TrySetResult(stage.String("text") ?? "");
        if (stage.String("type") != "server_status") return;
        if (Interlocked.Increment(ref statusCount) == 1) connected.TrySetResult(true);
        else reconnected.TrySetResult(true);
    };

    var configuration = new ClientConfig
    {
        ServerWsUrl = "ws" + url[4..] + "/ws/bridge", Token = "incorrect",
        ClientId = "fixture-client", ClientName = "Fixture & Client"
    };
    bridge.Reconnect(configuration);
    await rejected.Task.WaitAsync(timeout.Token);
    configuration = configuration with { Token = "test + token" };
    bridge.Reconnect(configuration);
    await connected.Task.WaitAsync(timeout.Token);
    Check(bridge.TrySend(new { type = "text_speak", req_id = "fixture", channel = "speak", text = "你好" }),
        "A connected client could not enqueue a message.");
    Check(await asr.Task.WaitAsync(timeout.Token) == "你好" && receivedText == "你好", "Stage or UTF-8 text was lost.");
    var health = await bridge.GetJsonAsync(configuration, "/api/v1/health", timeout.Token);
    var wav = await bridge.TestTtsAsync(configuration, new { text = "fixture" }, timeout.Token);
    Check(health.Bool("ok") == true && Encoding.ASCII.GetString(wav, 0, 4) == "RIFF", "Authenticated REST did not return health/audio.");
    var saved = await bridge.PutJsonAsync(configuration, "/api/v1/cloud-config", new { EngineMode = "cloud_bailian" }, timeout.Token);
    var tested = await bridge.PostJsonAsync(configuration, "/api/v1/cloud-config/test", new { TestRequest = true }, timeout.Token);
    var loop = await bridge.PatchJsonAsync(configuration, "/api/v1/memory/loops/42", new { Status = "done" }, timeout.Token);
    Check(loop.String("status") == "done", "The authenticated memory loop PATCH did not serialize its status.");
    await bridge.DeleteAsync(configuration, "/api/v1/voices/fixture", timeout.Token);
    Check(saved.String("engine_mode") == "cloud_bailian" && tested.Bool("test_request") == true,
        "An authenticated cloud JSON proxy failed to serialize the request.");
    var oldSession = bridge.SessionId;
    Check(await timed.Task.WaitAsync(timeout.Token) < 5000, "WebSocket RTT was unrealistic.");
    await reconnected.Task.WaitAsync(timeout.Token);
    Check(oldSession != 0 && oldSession != bridge.SessionId
        && !bridge.TrySend(new { type = "fixture_old_stream" }, oldSession), "A stale stream could enter a new socket session.");
    bridge.Dispose();
    await app.StopAsync(timeout.Token);
}

static async Task TestNativeAudio()
{
    Check(ProcessLoopbackCapture.IsSupported, "This Windows build lacks native per-process loopback.");
    var devices = AudioDeviceManager.Enumerate();
    var output = devices.CableInput ?? throw new InvalidOperationException("VB-Cable render device is unavailable.");
    var captureDevice = devices.CableOutput ?? throw new InvalidOperationException("VB-Cable capture device is unavailable.");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    var processSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var cableSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    static void Measure(ReadOnlySpan<float> data, TaskCompletionSource<bool> result)
    {
        foreach (var sample in data)
            if (Math.Abs(sample) > 0.035f) { result.TrySetResult(true); return; }
    }

    using var capture = new ProcessLoopbackCapture(Environment.ProcessId, data => Measure(data, processSignal),
        error => processSignal.TrySetException(error));
    using var cable = new WasapiInput(captureDevice.Id, false, data => Measure(data, cableSignal),
        error => cableSignal.TrySetException(error));
    while (!capture.Running && !processSignal.Task.IsCompleted) await Task.Delay(25, timeout.Token);
    if (processSignal.Task.IsFaulted) await processSignal.Task;
    using var player = new AudioPlaybackEngine();
    await player.PlayAsync(AudioPlaybackEngine.TestTone(), output.Id).WaitAsync(timeout.Token);
    await Task.WhenAll(processSignal.Task, cableSignal.Task).WaitAsync(timeout.Token);
}

static async Task TestLiveServer()
{
    using var bridge = new BridgeWsClient();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    var config = new ClientConfig();
    var share = await bridge.GetJsonAsync(config, "/api/v1/connect-info", timeout.Token);
    config = config with { Token = share.String("token") ?? "" };
    Check(config.Token.Length != 0, "Local server did not issue a token.");
    var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var translated = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var spoken = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    bridge.StateChanged += state => { if (state.State == "connected") connected.TrySetResult(true); };
    bridge.MessageReceived += message =>
    {
        switch (message.String("type"))
        {
            case "stage_translate": translated.TrySetResult(message.String("trg_text") ?? ""); break;
            case "stage_tts": spoken.TrySetResult(Convert.FromBase64String(message.String("audio_b64") ?? "")); break;
            case "stage_error": spoken.TrySetException(new InvalidOperationException(message.String("message"))); break;
        }
    };
    bridge.Reconnect(config);
    await connected.Task.WaitAsync(timeout.Token);
    Check(bridge.TrySend(new
    {
        type = "text_speak", req_id = Guid.NewGuid().ToString(), channel = "speak", src_lang = "zh", trg_lang = "en",
        text = "你好，今天通话顺利。", translate_enabled = true, tts_enabled = true,
        tts_voice = "af_alloy", tts_speed = 1.0
    }), "Failed to send live WebSocket text.");
    var response = await spoken.Task.WaitAsync(timeout.Token);
    Check((await translated.Task.WaitAsync(timeout.Token)).Length > 0, "No live translation arrived.");
    using var wav = new WaveFileReader(new MemoryStream(response));
    Check(wav.SampleCount > 0 && wav.WaveFormat.Channels == 1, "Live TTS returned no usable WAV audio.");
}
