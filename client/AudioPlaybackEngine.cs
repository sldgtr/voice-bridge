using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace VoiceBridge.Client;

internal sealed class AudioPlaybackEngine : IDisposable
{
    private sealed record Playback(string DeviceId, float Volume, CancellationToken Token,
        TaskCompletionSource<bool> Completion, byte[]? Wav = null, PcmStream? Stream = null);

    private sealed class PcmStream : IWaveProvider
    {
        private readonly object sync = new();
        private BufferedWaveProvider buffer;
        private bool final;
        public readonly string Id;
        public readonly CancellationTokenSource Stop = new();
        public readonly TaskCompletionSource<bool> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PcmStream(string id, WaveFormat format)
        {
            Id = id;
            WaveFormat = format;
            buffer = new(format) { ReadFully = false };
        }

        public WaveFormat WaveFormat { get; }

        public bool Push(byte[] pcm, bool isFinal)
        {
            lock (sync)
            {
                if (final || Stop.IsCancellationRequested) return false;
                if (pcm.Length % WaveFormat.BlockAlign != 0)
                    throw new InvalidDataException("流式音频分片未对齐 PCM16 帧。");
                if (pcm.Length > 0)
                {
                    var needed = checked(buffer.BufferedBytes + pcm.Length);
                    if (needed > buffer.BufferLength)
                    {
                        var saved = new byte[buffer.BufferedBytes];
                        buffer.Read(saved, 0, saved.Length);
                        buffer = new(WaveFormat) { ReadFully = false,
                            BufferLength = Math.Max(needed, checked(2 * buffer.BufferLength)) };
                        buffer.AddSamples(saved, 0, saved.Length);
                    }
                    buffer.AddSamples(pcm, 0, pcm.Length);
                    Ready.TrySetResult(true);
                }
                final = isFinal;
                if (final) Ready.TrySetResult(false);
                return true;
            }
        }

        public int Read(byte[] target, int offset, int count)
        {
            lock (sync)
            {
                var read = buffer.Read(target, offset, count);
                if (final || read == count) return read;
                // A temporary network underrun must not end the WASAPI session.
                Array.Clear(target, offset + read, count - read);
                return count;
            }
        }
    }

    private sealed class MeteredSamples : ISampleProvider
    {
        private readonly ISampleProvider source;
        private readonly float volume;
        private readonly Action<float> meter;
        public MeteredSamples(ISampleProvider source, float volume, Action<float> meter)
            => (this.source, this.volume, this.meter) = (source, volume, meter);

        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var read = source.Read(buffer, offset, count);
            float peak = 0;
            for (var i = offset; i < offset + read; i++)
            {
                buffer[i] *= volume;
                peak = Math.Max(peak, Math.Abs(buffer[i]));
            }
            meter(Math.Min(1, peak));
            return read;
        }
    }

    private readonly object sync = new();
    private readonly Channel<Playback> queue = Channel.CreateBounded<Playback>(12);
    private readonly Dictionary<string, PcmStream> streams = new(StringComparer.Ordinal);
    private readonly Func<IWaveProvider, string, CancellationToken, Task> playOutput;
    private readonly Task worker;
    private CancellationTokenSource generation = new();
    private bool disposed;
    private volatile float peak;
    private volatile bool playingWav;
    private long lastAudible;
    public float Peak => peak;
    public bool IsAudible => playingWav || (Interlocked.Read(ref lastAudible) is var last && last != 0
        && Environment.TickCount64 - last < 250);

    public AudioPlaybackEngine() : this(PlayOnDeviceAsync) { }

    internal AudioPlaybackEngine(Func<IWaveProvider, string, CancellationToken, Task> playOutput)
    {
        this.playOutput = playOutput;
        worker = Task.Run(RunAsync);
    }

    public Task PlayAsync(byte[] wav, string deviceId, float volume = 1)
    {
        lock (sync)
        {
            if (disposed) return Task.FromCanceled(new CancellationToken(true));
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clip = new Playback(deviceId, volume, generation.Token, completion, Wav: wav);
            if (!queue.Writer.TryWrite(clip))
                completion.TrySetException(new InvalidOperationException("音频播放队列已满。"));
            return completion.Task;
        }
    }

    public Task StartStream(string streamId, string deviceId, int sampleRate, int channels = 1, float volume = 1f)
    {
        if (string.IsNullOrEmpty(streamId)) throw new ArgumentException("缺少流式音频 ID。", nameof(streamId));
        if (sampleRate <= 0 || channels <= 0)
            throw new ArgumentException("流式音频的采样率或声道数无效。");
        lock (sync)
        {
            if (disposed) return Task.FromCanceled(new CancellationToken(true));
            if (streams.ContainsKey(streamId)) throw new InvalidOperationException("流式音频已开始播放。");
            var stream = new PcmStream(streamId, new WaveFormat(sampleRate, 16, channels));
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            streams.Add(streamId, stream);
            if (!queue.Writer.TryWrite(new(deviceId, volume, stream.Stop.Token, completion, Stream: stream)))
            {
                streams.Remove(streamId);
                stream.Stop.Dispose();
                completion.TrySetException(new InvalidOperationException("音频播放队列已满。"));
            }
            return completion.Task;
        }
    }

    public bool PushStreamChunk(string streamId, byte[] pcmS16Le, bool isFinal)
    {
        lock (sync) return streams.TryGetValue(streamId, out var stream) && stream.Push(pcmS16Le, isFinal);
    }

    public void CancelStream(string streamId)
    {
        lock (sync)
            if (streams.TryGetValue(streamId, out var stream)) stream.Stop.Cancel();
    }

    public void Stop()
    {
        lock (sync)
        {
            if (disposed) return;
            var previous = generation;
            generation = new CancellationTokenSource();
            previous.Cancel();
            previous.Dispose();
            foreach (var stream in streams.Values) stream.Stop.Cancel();
        }
    }

    private async Task RunAsync()
    {
        await foreach (var job in queue.Reader.ReadAllAsync())
        {
            Exception? failure = null;
            try
            {
                job.Token.ThrowIfCancellationRequested();
                if (job.Stream is { } pcm)
                {
                    if (await pcm.Ready.Task.WaitAsync(job.Token))
                        await playOutput(Metered(pcm.ToSampleProvider(), job.Volume), job.DeviceId, job.Token);
                }
                else await PlayClipAsync(job);
            }
            catch (Exception error) { failure = error; }
            finally
            {
                peak = 0;
                if (playingWav) Interlocked.Exchange(ref lastAudible, Environment.TickCount64);
                playingWav = false;
                lock (sync)
                {
                    if (job.Token.IsCancellationRequested) job.Completion.TrySetCanceled(job.Token);
                    else if (failure is not null) job.Completion.TrySetException(failure);
                    else job.Completion.TrySetResult(true);
                    if (job.Stream is { } stream)
                    {
                        streams.Remove(stream.Id);
                        stream.Stop.Dispose();
                    }
                }
            }
        }
    }

    private async Task PlayClipAsync(Playback clip)
    {
        using var stream = new MemoryStream(clip.Wav!, writable: false);
        using var reader = new WaveFileReader(stream);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(clip.Token);
        deadline.CancelAfter(reader.TotalTime + TimeSpan.FromSeconds(10));
        playingWav = true;
        try { await playOutput(Metered(reader.ToSampleProvider(), clip.Volume), clip.DeviceId, deadline.Token); }
        catch (OperationCanceledException) when (!clip.Token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("WAV 音频播放超时。");
        }
    }

    private IWaveProvider Metered(ISampleProvider source, float volume) =>
        new SampleToWaveProvider(new MeteredSamples(source, volume, level =>
        {
            peak = level;
            if (level > 0) Interlocked.Exchange(ref lastAudible, Environment.TickCount64);
        }));

    private static async Task PlayOnDeviceAsync(IWaveProvider source, string deviceId, CancellationToken token)
    {
        using var devices = new MMDeviceEnumerator();
        using var device = devices.GetDevice(deviceId);
        using var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 60);
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStopped += (_, playback) =>
        {
            if (playback.Exception is not null) finished.TrySetException(playback.Exception);
            else finished.TrySetResult(true);
        };
        output.Init(source);
        token.ThrowIfCancellationRequested();
        output.Play();
        try
        {
            await finished.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
        }
        finally { output.Stop(); }
    }

    public static byte[] EncodeWav(short[] samples)
    {
        using var stream = new MemoryStream();
        using (var writer = new WaveFileWriter(stream, new WaveFormat(SpeechSegmenter.SampleRate, 16, 1)))
            writer.WriteSamples(samples, 0, samples.Length);
        return stream.ToArray();
    }

    public static byte[] TestTone()
    {
        const int note = 3520, gap = 640;
        var pcm = new short[note * 2 + gap];
        foreach (var (start, frequency) in new[] { (0, 440), (note + gap, 660) })
        {
            for (var i = 0; i < note; i++)
            {
                var fade = Math.Min(1, Math.Min(i / 240.0, (note - i - 1) / 800.0));
                pcm[start + i] = (short)(8500 * fade * Math.Sin(2 * Math.PI * frequency * i / SpeechSegmenter.SampleRate));
            }
        }
        return EncodeWav(pcm);
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            generation.Cancel();
            generation.Dispose();
            foreach (var stream in streams.Values) stream.Stop.Cancel();
            queue.Writer.TryComplete();
        }
    }
}
