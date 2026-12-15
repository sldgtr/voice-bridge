using System.Buffers.Binary;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;

namespace VoiceBridge.Client;

internal delegate void SamplesAvailable(ReadOnlySpan<float> samples);

internal sealed class CaptureAudio
{
    private readonly WaveFormat format;
    private readonly bool ieeeFloat;
    private readonly WdlResampler? resampler;
    private readonly SamplesAvailable publish;
    private float[] mono = Array.Empty<float>();
    private float[] output = Array.Empty<float>();
    private static readonly Guid FloatSubFormat = new("00000003-0000-0010-8000-00AA00389B71");
    private static readonly Guid PcmSubFormat = new("00000001-0000-0010-8000-00AA00389B71");

    public CaptureAudio(WaveFormat format, SamplesAvailable publish)
    {
        this.format = format;
        this.publish = publish;
        ieeeFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
            || format is WaveFormatExtensible extensible && extensible.SubFormat == FloatSubFormat;
        var isPcm = format.Encoding == WaveFormatEncoding.Pcm
            || format is WaveFormatExtensible pcm && pcm.SubFormat == PcmSubFormat;
        if ((ieeeFloat && format.BitsPerSample != 32) || (!ieeeFloat && (!isPcm || format.BitsPerSample is not (16 or 24 or 32))))
            throw new NotSupportedException($"不支持声卡采样格式 {format}。");
        if (format.SampleRate != SpeechSegmenter.SampleRate)
        {
            resampler = new WdlResampler();
            resampler.SetMode(true, 2, false);
            resampler.SetFeedMode(true);
            resampler.SetRates(format.SampleRate, SpeechSegmenter.SampleRate);
        }
    }

    public void Push(ReadOnlySpan<byte> bytes)
    {
        var frames = bytes.Length / format.BlockAlign;
        if (frames == 0) return;
        if (mono.Length < frames) mono = new float[frames];
        var bytesPerSample = format.BitsPerSample / 8;
        for (var frame = 0; frame < frames; frame++)
        {
            var index = frame * format.BlockAlign;
            double sum = 0;
            for (var channel = 0; channel < format.Channels; channel++, index += bytesPerSample)
            {
                var sample = bytes[index..];
                sum += bytesPerSample switch
                {
                    2 => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768f,
                    3 => ((sample[2] << 24) | (sample[1] << 16) | (sample[0] << 8)) / 2147483648f,
                    _ => ieeeFloat ? BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(sample))
                        : BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648f
                };
            }
            mono[frame] = (float)(sum / format.Channels);
        }
        if (resampler is null)
        {
            publish(mono.AsSpan(0, frames));
            return;
        }

        var inputFrames = resampler.ResamplePrepare(frames, 1, out var input, out var inputOffset);
        mono.AsSpan(0, inputFrames).CopyTo(input.AsSpan(inputOffset));
        var capacity = (int)Math.Ceiling((double)frames * SpeechSegmenter.SampleRate / format.SampleRate) + 64;
        if (output.Length < capacity) output = new float[capacity];
        var written = resampler.ResampleOut(output, 0, inputFrames, capacity, 1);
        if (written > 0) publish(output.AsSpan(0, written));
    }
}

internal sealed class WasapiInput : IDisposable
{
    private readonly MMDevice device;
    private readonly WasapiCapture capture;
    public bool IsRunning => capture.CaptureState is CaptureState.Capturing or CaptureState.Starting;

    public WasapiInput(string deviceId, bool loopback, SamplesAvailable samples, Action<Exception> onError)
    {
        using var devices = new MMDeviceEnumerator();
        device = devices.GetDevice(deviceId);
        WasapiCapture? created = null;
        try
        {
            created = loopback ? new WasapiLoopbackCapture(device) : new WasapiCapture(device, true, 60);
            capture = created;
            var converter = new CaptureAudio(capture.WaveFormat, samples);
            capture.DataAvailable += (_, data) => converter.Push(data.Buffer.AsSpan(0, data.BytesRecorded));
            capture.RecordingStopped += (_, stopped) =>
            {
                if (stopped.Exception is not null) onError(stopped.Exception);
            };
            capture.StartRecording();
        }
        catch
        {
            created?.Dispose();
            device.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        capture.Dispose();
        device.Dispose();
    }
}
