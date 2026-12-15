namespace VoiceBridge.Client;

internal enum SpeechStreamPhase { Started, Chunk, Ended, Cancelled }

internal readonly record struct SpeechStreamEvent(string Id, SpeechStreamPhase Phase, short[] Pcm);

internal sealed class SpeechSegmenter
{
    public const int SampleRate = 16000;
    internal const int FrameSize = 320;
    private const int OnsetFrames = 6;
    private const int PreRollFrames = 13 + OnsetFrames;
    private const int MinimumVoicedFrames = 15;
    private const int StreamChunkSize = 1600;

    private readonly float[] frame = new float[FrameSize];
    private readonly short[] preRoll = new short[PreRollFrames * FrameSize];
    private readonly List<short> phrase = new(3 * SampleRate);
    private readonly Action<short[], bool> emit;
    private readonly Func<bool>? streamingEnabled;
    private readonly Action<SpeechStreamEvent>? emitStream;
    private string? streamId;
    private int streamPosition;
    private readonly bool highpass;
    private readonly bool noiseGate;
    private readonly int pauseFrames;
    private readonly int maxFrames;
    private readonly double thresholdDb;
    private readonly float highPassAlpha = MathF.Exp(-2 * MathF.PI * 85 / SampleRate);
    private int frameLength, preWrite, preCount, onset, silence, voiced, phraseFrames;
    private float previousInput, previousOutput, peak, gain = 1;
    private bool gate;

    public SpeechSegmenter(Action<short[]> emit, double thresholdDb, int pauseMs, int maxPhraseSec, bool preprocess, bool? noiseGate = null)
        : this((samples, _) => emit(samples), thresholdDb, pauseMs, maxPhraseSec, preprocess, noiseGate) { }

    public SpeechSegmenter(Action<short[], bool> emit, double thresholdDb, int pauseMs, int maxPhraseSec,
        bool preprocess, bool? noiseGate = null, Func<bool>? streamingEnabled = null,
        Action<SpeechStreamEvent>? emitStream = null)
    {
        this.emit = emit;
        this.streamingEnabled = streamingEnabled;
        this.emitStream = emitStream;
        this.thresholdDb = thresholdDb;
        highpass = preprocess;
        this.noiseGate = noiseGate ?? preprocess;
        pauseFrames = (pauseMs + 19) / 20;
        maxFrames = maxPhraseSec * 50;
    }

    public float Peak => peak;
    public bool GateOpen => gate;

    public void Push(ReadOnlySpan<float> samples, double extraThresholdDb = 0)
    {
        foreach (var sample in samples)
        {
            var value = float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) : 0;
            if (highpass)
            {
                var filtered = highPassAlpha * (previousOutput + value - previousInput);
                previousInput = value;
                previousOutput = filtered;
                value = filtered;
            }
            frame[frameLength++] = value;
            if (frameLength != frame.Length) continue;
            frameLength = 0;
            ProcessFrame(extraThresholdDb);
        }
    }

    private void ProcessFrame(double extraThresholdDb)
    {
        double energy = 0;
        float framePeak = 0;
        foreach (var value in frame)
        {
            energy += value * value;
            framePeak = Math.Max(framePeak, Math.Abs(value));
        }
        peak = Math.Min(1, Math.Max(framePeak, peak * 0.73f));
        var threshold = Math.Pow(10, (thresholdDb + extraThresholdDb - (gate ? 3 : 0)) / 20);
        var above = Math.Sqrt(energy / FrameSize) >= threshold;
        Span<short> pcm = stackalloc short[FrameSize];
        for (var i = 0; i < FrameSize; i++) pcm[i] = ToPcm(frame[i]);

        if (!gate)
        {
            pcm.CopyTo(preRoll.AsSpan(preWrite, FrameSize));
            preWrite = (preWrite + FrameSize) % preRoll.Length;
            preCount = Math.Min(preCount + FrameSize, preRoll.Length);
            onset = above ? onset + 1 : 0;
            if (onset < OnsetFrames) return;
            var first = (preWrite - preCount + preRoll.Length) % preRoll.Length;
            for (var i = 0; i < preCount; i++) phrase.Add(preRoll[(first + i) % preRoll.Length]);
            phraseFrames = preCount / FrameSize;
            voiced = onset;
            preCount = 0;
            gain = 1;
            gate = true;
            StartStream();
            return;
        }

        silence = above ? 0 : silence + 1;
        if (above) voiced++;
        var targetGain = noiseGate && !above ? 0.20f : 1f;
        var smoothing = above ? 0.035f : 0.0025f;
        foreach (var value in frame)
        {
            gain += (targetGain - gain) * smoothing;
            phrase.Add(ToPcm(value * gain));
        }
        phraseFrames++;
        if (phraseFrames == 1) StartStream();
        if (streamId is { } id && phrase.Count - streamPosition >= StreamChunkSize)
        {
            emitStream!(new(id, SpeechStreamPhase.Chunk, phrase.GetRange(streamPosition, StreamChunkSize).ToArray()));
            streamPosition += StreamChunkSize;
        }
        if (silence >= pauseFrames) Finish(trimSilence: true, continueVoiced: false);
        else if (phraseFrames >= maxFrames) Finish(trimSilence: false, continueVoiced: above);
    }

    public void Flush()
    {
        if (gate && frameLength > 0)
        {
            Array.Clear(frame, frameLength, frame.Length - frameLength);
            frameLength = 0;
            ProcessFrame(0);
        }
        Finish(trimSilence: true, continueVoiced: false);
        Reset();
    }

    public void Reset()
    {
        if (streamId is { } id) emitStream!(new(id, SpeechStreamPhase.Cancelled, Array.Empty<short>()));
        streamId = null;
        streamPosition = 0;
        phrase.Clear();
        frameLength = preWrite = preCount = onset = silence = voiced = phraseFrames = 0;
        previousInput = previousOutput = peak = 0;
        gain = 1;
        gate = false;
    }

    private void Finish(bool trimSilence, bool continueVoiced)
    {
        var length = phrase.Count;
        if (trimSilence) length -= Math.Max(0, silence - 5) * FrameSize;
        var samples = voiced >= MinimumVoicedFrames && length > 0
            ? phrase.GetRange(0, length).ToArray() : null;
        var id = streamId;
        if (id is not null)
        {
            var tail = samples is null ? Array.Empty<short>() : phrase.GetRange(streamPosition, phrase.Count - streamPosition).ToArray();
            emitStream!(new(id, samples is null ? SpeechStreamPhase.Cancelled : SpeechStreamPhase.Ended, tail));
        }
        streamId = null;
        streamPosition = 0;
        phrase.Clear();
        voiced = silence = onset = phraseFrames = 0;
        gate = continueVoiced;
        if (samples is not null) emit(samples, id is not null);
    }

    private void StartStream()
    {
        if (emitStream is null || streamingEnabled?.Invoke() == false) return;
        streamId = Guid.NewGuid().ToString("N");
        streamPosition = phrase.Count;
        emitStream(new(streamId, SpeechStreamPhase.Started, phrase.ToArray()));
    }

    internal static short ToPcm(float sample) => (short)Math.Clamp(sample * 32768f, short.MinValue, short.MaxValue);
}
