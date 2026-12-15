namespace VoiceBridge.Client;

internal sealed class VoiceSampleRecorder : IDisposable
{
    private const int Rate = SpeechSegmenter.SampleRate;
    private const int MaximumSamples = 20 * Rate;
    private const int MinimumSamples = 3 * Rate;

    private sealed class Recording
    {
        public readonly short[] Samples = new short[MaximumSamples];
        public readonly long StartedAt = Environment.TickCount64;
        public int Count;
        public float Peak;
        public Exception? Error;

        public void Push(ReadOnlySpan<float> samples)
        {
            lock (Samples)
            {
                var length = Math.Min(samples.Length, Samples.Length - Count);
                if (length == 0) return;
                float peak = 0;
                foreach (var sample in samples[..length])
                {
                    var clean = float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) : 0;
                    Samples[Count++] = SpeechSegmenter.ToPcm(clean);
                    peak = Math.Max(peak, Math.Abs(clean));
                }
                Peak = peak;
            }
        }
    }

    private Recording? active;
    private WasapiInput? input;
    private double readySeconds;
    public byte[]? Wav { get; private set; }

    public void Start(string deviceId)
    {
        if (active is not null) throw new InvalidOperationException("麦克风样本正在录制。");
        var recording = new Recording();
        input = new WasapiInput(deviceId, false, recording.Push, error =>
        {
            lock (recording.Samples) recording.Error = error;
        });
        Wav = null;
        active = recording;
    }

    public (double Seconds, float Peak, bool Full, Exception? Error)? Status()
    {
        if (active is not { } recording) return null;
        lock (recording.Samples)
            return ((double)recording.Count / Rate, recording.Peak,
                recording.Count == MaximumSamples || Environment.TickCount64 - recording.StartedAt >= 20000, recording.Error);
    }

    public (bool Ready, double Seconds) Stop(bool cancel)
    {
        if (active is not { } recording)
        {
            if (cancel) Wav = null;
            return (Wav is not null, Wav is null ? 0 : readySeconds);
        }
        active = null;
        var capture = input;
        input = null;
        capture?.Dispose();

        var seconds = (double)recording.Count / Rate;
        Wav = cancel || recording.Error is not null || recording.Count < MinimumSamples ? null
            : AudioPlaybackEngine.EncodeWav(recording.Samples.AsSpan(0, recording.Count).ToArray());
        readySeconds = Wav is null ? 0 : seconds;
        return (Wav is not null, cancel ? 0 : seconds);
    }

    public void Dispose() => Stop(cancel: true);
}
