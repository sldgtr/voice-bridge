namespace VoiceBridge.Client;

internal sealed class MicCaptureEngine : IDisposable
{
    private readonly object sync = new();
    private readonly Func<bool> playbackAudible;
    private readonly Action<short[], bool> send;
    private readonly Func<bool> streamingEnabled;
    private readonly Action<SpeechStreamEvent> sendStream;
    private readonly Action<Exception> error;
    private WasapiInput? input;
    private SpeechSegmenter segmenter;
    private volatile string? deviceId;
    private bool accepting, echoGuard;
    private bool disposed;

    public MicCaptureEngine(Func<bool> playbackAudible, Action<short[], bool> send, Action<Exception> error,
        Func<bool> streamingEnabled, Action<SpeechStreamEvent> sendStream)
    {
        this.playbackAudible = playbackAudible;
        this.send = send;
        this.error = error;
        this.streamingEnabled = streamingEnabled;
        this.sendStream = sendStream;
        segmenter = new SpeechSegmenter(send, -38, 700, 15, true);
    }

    public bool Active => input?.IsRunning == true;
    public (float Peak, bool Gate) Meters
    {
        get { lock (sync) return (segmenter.Peak, segmenter.GateOpen); }
    }

    public void Configure(ClientConfig config)
    {
        lock (sync)
        {
            segmenter.Reset();
            segmenter = new SpeechSegmenter(send, config.GateThresholdDb, config.PauseMs,
                config.MaxPhraseSec, config.HighpassEnabled, config.DenoiseEnabled, streamingEnabled, sendStream);
            echoGuard = config.EchoGuardEnabled;
        }
    }

    public void SetInput(string? id)
    {
        if (disposed || (deviceId == id && (id is null || Active))) return;
        deviceId = null;
        var previous = input;
        input = null;
        previous?.Dispose();
        lock (sync) segmenter.Reset();
        deviceId = id;
        if (id is null) return;
        try
        {
            input = new WasapiInput(id, false, samples =>
            {
                lock (sync)
                {
                    if (!accepting || deviceId != id) return;
                    segmenter.Push(samples, echoGuard && playbackAudible() ? 8 : 0);
                }
            }, problem =>
            {
                if (deviceId == id) error(problem);
            });
        }
        catch (Exception problem) { error(problem); }
    }

    public void SetAccepting(bool enabled, bool sendPending = false)
    {
        lock (sync)
        {
            if (accepting == enabled) return;
            accepting = enabled;
            if (!enabled)
            {
                if (sendPending) segmenter.Flush();
                else segmenter.Reset();
            }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        SetInput(null);
        disposed = true;
    }
}
