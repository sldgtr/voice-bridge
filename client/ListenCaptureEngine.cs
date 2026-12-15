namespace VoiceBridge.Client;

internal sealed record BoundAudioApp(string ProcessName, int Pid, bool Capturing);

internal sealed class ListenCaptureEngine : IDisposable
{
    private sealed class SampleQueue
    {
        private readonly float[] data = new float[SpeechSegmenter.SampleRate / 2];
        private int position, count;

        public void Write(ReadOnlySpan<float> samples)
        {
            lock (data)
            {
                foreach (var sample in samples)
                {
                    data[(position + count) % data.Length] = sample;
                    if (count == data.Length) position = (position + 1) % data.Length;
                    else count++;
                }
            }
        }

        public void Mix(Span<float> target)
        {
            lock (data)
            {
                var read = Math.Min(count, target.Length);
                for (var i = 0; i < read; i++) target[i] += data[(position + i) % data.Length];
                position = (position + read) % data.Length;
                count -= read;
            }
        }

        public void Clear()
        {
            lock (data) count = 0;
        }
    }

    private sealed record Source(AudioProcess Process, ProcessLoopbackCapture Capture, SampleQueue Queue);
    private readonly Dictionary<int, Source> sources = new();
    private readonly Dictionary<int, (long Birth, string Message)> failed = new();
    private readonly object sync = new();
    private readonly SampleQueue systemQueue = new();
    private readonly Func<bool> anyPlayback;
    private readonly Action<short[], bool> send;
    private readonly Func<bool> streamingEnabled;
    private readonly Action<SpeechStreamEvent> sendStream;
    private readonly Action<Exception> systemError;
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private SpeechSegmenter segmenter;
    private WasapiInput? systemInput;
    private string? systemId;
    private bool wantSystem;
    private bool shuttingDown;

    public ListenCaptureEngine(Func<bool> anyPlayback, Action<short[], bool> send, Action<Exception> systemError,
        Func<bool> streamingEnabled, Action<SpeechStreamEvent> sendStream)
    {
        this.anyPlayback = anyPlayback;
        this.send = send;
        this.systemError = systemError;
        this.streamingEnabled = streamingEnabled;
        this.sendStream = sendStream;
        segmenter = new SpeechSegmenter(send, -38, 700, 15, true);
        worker = Task.Run(() => RunMixerAsync(stop.Token));
    }

    public bool SystemFallback { get { lock (sync) return wantSystem; } }
    public string? ProcessError
    {
        get { lock (sync) return failed.Count == 0 ? null : failed.First().Value.Message; }
    }
    public bool Active
    {
        get { lock (sync) return systemInput?.IsRunning == true || sources.Values.Any(x => x.Capture.Running); }
    }
    public BoundAudioApp[] BoundApps
    {
        get
        {
            lock (sync)
                return sources.Values.Select(x => new BoundAudioApp(x.Process.Name, x.Process.Pid, x.Capture.Running))
                    .OrderBy(x => x.Pid).ToArray();
        }
    }

    public (float Peak, bool Gate) Meters
    {
        get { lock (sync) return (segmenter.Peak, segmenter.GateOpen); }
    }

    public void Configure(ClientConfig config)
    {
        lock (sync)
        {
            segmenter.Reset();
            segmenter = new SpeechSegmenter(send, config.ListenGateDb, config.ListenPauseMs,
                config.MaxPhraseSec, config.HighpassEnabled, config.DenoiseEnabled, streamingEnabled, sendStream);
        }
    }

    public void Rebind(bool active, bool systemMode, AudioProcess[] roots, string? defaultDevice)
    {
        lock (sync)
        {
            if (shuttingDown) return;
            var wantedRoots = active && !systemMode && ProcessLoopbackCapture.IsSupported
                ? roots.ToDictionary(x => x.Pid) : new Dictionary<int, AudioProcess>();
            var sourceChanged = false;
            foreach (var (pid, source) in sources.ToArray())
            {
                if (wantedRoots.TryGetValue(pid, out var current) && current.StartedAt == source.Process.StartedAt
                    && !source.Capture.Completed) continue;
                sources.Remove(pid);
                source.Capture.Dispose();
                sourceChanged = true;
            }
            foreach (var (pid, fault) in failed.ToArray())
            {
                if (!wantedRoots.TryGetValue(pid, out var root) || root.StartedAt != fault.Birth)
                    failed.Remove(pid);
            }

            foreach (var root in wantedRoots.Values)
            {
                if (sources.ContainsKey(root.Pid) || failed.ContainsKey(root.Pid)) continue;
                var queue = new SampleQueue();
                var capture = new ProcessLoopbackCapture(root.Pid, queue.Write, error =>
                {
                    lock (sync)
                    {
                        if (sources.TryGetValue(root.Pid, out var current) && ReferenceEquals(current.Queue, queue))
                            failed[root.Pid] = (root.StartedAt, error.Message);
                    }
                });
                sources.Add(root.Pid, new Source(root, capture, queue));
                sourceChanged = true;
            }

            // If all requested roots have failed, offer endpoint loopback with echo protection.
            var nextSystem = active && (systemMode || (roots.Length != 0 && !ProcessLoopbackCapture.IsSupported)
                || wantedRoots.Count != 0 && failed.Count == wantedRoots.Count);
            var nextId = nextSystem ? defaultDevice : null;
            if (sourceChanged || wantSystem != nextSystem || nextId != systemId)
            {
                segmenter.Reset();
                systemQueue.Clear();
            }
            wantSystem = nextSystem;
            if (!active) segmenter.Reset();
            if (systemId == nextId && (nextId is null || systemInput?.IsRunning == true)) return;
            systemInput?.Dispose();
            systemInput = null;
            systemId = nextId;
            if (nextId is null) return;
            try
            {
                systemInput = new WasapiInput(nextId, true, systemQueue.Write, systemError);
            }
            catch (Exception error) { systemError(error); }
        }
    }

    private async Task RunMixerAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        var mix = new float[SpeechSegmenter.FrameSize];
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                lock (sync)
                {
                    if (systemInput is null && sources.Count == 0) continue;
                    Array.Clear(mix);
                    if (wantSystem)
                    {
                        systemQueue.Mix(mix);
                        if (anyPlayback()) Array.Clear(mix);
                    }
                    else
                    {
                        foreach (var source in sources.Values) source.Queue.Mix(mix);
                    }
                    for (var i = 0; i < mix.Length; i++) mix[i] = Math.Clamp(mix[i], -1, 1);
                    segmenter.Push(mix);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        lock (sync)
        {
            shuttingDown = true;
            segmenter.Reset();
            systemInput?.Dispose();
            systemInput = null;
            foreach (var source in sources.Values) source.Capture.Dispose();
            sources.Clear();
        }
        stop.Cancel();
        _ = worker.ContinueWith(_ => stop.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
