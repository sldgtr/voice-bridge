using System.Buffers.Binary;
using NAudio.Wave;
using VoiceBridge.Client;

internal static class StreamingAudioTests
{
    private const int Rate = SpeechSegmenter.SampleRate;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static Task Speech()
    {
        var frames = new List<SpeechStreamEvent>();
        var phrases = new List<(short[] Pcm, bool Streamed)>();
        var enabled = true;
        var segmenter = new SpeechSegmenter((pcm, streamed) => phrases.Add((pcm, streamed)),
            -38, 150, 1, false, streamingEnabled: () => enabled, emitStream: frames.Add);
        const int frame = SpeechSegmenter.FrameSize;
        var voiced = Enumerable.Repeat(0.25f, 60 * frame).ToArray();
        segmenter.Push(new float[13 * frame]);
        segmenter.Push(voiced.AsSpan(0, 5 * frame));
        Check(frames.Count == 0, "ASR started before the sixth voiced frame.");
        segmenter.Push(voiced.AsSpan(0, frame));
        Check(frames.Count == 1 && frames[0].Phase == SpeechStreamPhase.Started
            && frames[0].Pcm.Length == 19 * frame && frames[0].Pcm.Take(13 * frame).All(x => x == 0),
            "ASR start did not contain the expected pre-roll.");
        segmenter.Push(voiced.AsSpan(0, 4 * frame));
        Check(frames.Count == 1, "ASR emitted a chunk before 100 ms had accumulated.");
        segmenter.Push(voiced.AsSpan(0, 8 * frame));
        Check(frames.Count == 3 && frames.Skip(1).All(x => x.Phase == SpeechStreamPhase.Chunk && x.Pcm.Length == 1600),
            "ASR chunks were not emitted at 100-ms boundaries while speaking.");
        segmenter.Push(new float[8 * frame]);
        Check(frames[^1].Phase == SpeechStreamPhase.Ended && frames[^1].Pcm.Length < 1600
            && frames.Select(x => x.Id).Distinct().Count() == 1 && phrases.Count == 1 && phrases[0].Streamed,
            "Utterance did not end cleanly or failed to preserve the full local phrase.");
        Check(frames.SelectMany(x => x.Pcm).Take(phrases[0].Pcm.Length).SequenceEqual(phrases[0].Pcm),
            "The ASR frames lost or duplicated samples.");

        frames.Clear();
        segmenter.Push(voiced.AsSpan(0, 7 * frame));
        segmenter.Push(new float[8 * frame]);
        Check(frames[^1].Phase == SpeechStreamPhase.Cancelled && phrases.Count == 1,
            "A sub-threshold utterance was completed or entered the listen sample cache.");

        frames.Clear();
        segmenter.Push(voiced.AsSpan(0, 6 * frame));
        segmenter.Reset();
        Check(frames.Count == 2 && frames[1].Phase == SpeechStreamPhase.Cancelled && frames[0].Id == frames[1].Id,
            "Reset left an open server stream.");

        frames.Clear();
        segmenter.Push(voiced);
        Check(frames.Count(x => x.Phase == SpeechStreamPhase.Started) == 2
            && frames.Count(x => x.Phase == SpeechStreamPhase.Ended) == 1 && phrases[^1].Pcm.Length == Rate,
            "Maximum duration did not split continuous speech into successive streams.");
        segmenter.Reset();

        frames.Clear();
        enabled = false;
        segmenter.Push(voiced.AsSpan(0, 20 * frame));
        enabled = true;
        segmenter.Flush();
        Check(frames.Count == 0 && !phrases[^1].Streamed,
            "The mode changed midway through a phrase started in offline mode.");
        return Task.CompletedTask;
    }

    public static Task SampleBuffer()
    {
        static short[] Phrase(short marker, double seconds) => Enumerable.Repeat(marker, (int)(seconds * Rate)).ToArray();
        var samples = new VoiceSampleBuffer();
        Check(!samples.Add(Phrase(1, 0.79)) && samples.Seconds == 0, "A short sample entered the rolling buffer.");
        samples.Add(Phrase(2, 4.95));
        try
        {
            samples.Stitch();
            throw new Exception("The sample builder accepted less than five seconds.");
        }
        catch (InvalidOperationException error)
        {
            Check(error.Message == "已缓存的对方语音不足 5 秒（当前 4.9 秒），请等对方多说几句后再点提取。",
                "The sample builder reported enough time for a sample below the threshold.");
        }

        samples.Add(Phrase(3, 0.8));
        var stitched = samples.Stitch();
        var gapStart = (int)(4.95 * Rate);
        Check(stitched.Length == (int)(5.9 * Rate)
            && stitched.Take(gapStart).All(x => x == 2)
            && stitched.Skip(gapStart).Take(2400).All(x => x == 0)
            && stitched.Skip(gapStart + 2400).All(x => x == 3), "Stitched phrases or the 150-ms gap were malformed.");

        var full = new VoiceSampleBuffer();
        full.Add(Phrase(1, 10));
        full.Add(Phrase(2, 10));
        var latest = Phrase(3, 10);
        full.Add(latest);
        latest[0] = 99;
        Check(full.Seconds == 20 && full.Stitch().SequenceEqual(Phrase(3, 10)),
            "The buffer did not discard the oldest whole phrase or retain an independent copy.");
        full.Add(Phrase(4, 30));
        Check(full.Seconds == 25 && full.Stitch().Length == 15 * Rate && full.Stitch().All(x => x == 4),
            "Oversized phrases escaped the rolling or export duration bounds.");
        using var reader = new WaveFileReader(new MemoryStream(AudioPlaybackEngine.EncodeWav(stitched)));
        Check(reader.SampleCount == stitched.Length && reader.WaveFormat.SampleRate == Rate
            && reader.WaveFormat.BitsPerSample == 16 && reader.WaveFormat.Channels == 1,
            "Sample output was not a 16 kHz mono PCM16 WAV.");
        return Task.CompletedTask;
    }

    public static async Task Playback()
    {
        static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = Signal();
        var consume = Signal();
        var underrun = Signal();
        var readTail = Signal();
        var drained = Signal();
        var endPlayback = Signal();
        var playedWav = Signal();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        AudioPlaybackEngine? outputEngine = null;
        using var engine = outputEngine = new AudioPlaybackEngine(async (provider, device, token) =>
        {
            if (device == "wav")
            {
                Check(endPlayback.Task.IsCompleted, "WAV playback overlapped the PCM stream.");
                Check(provider.WaveFormat.SampleRate == Rate && provider.Read(new byte[16], 0, 16) == 16,
                    "Legacy WAV data was not passed to the output.");
                playedWav.TrySetResult(true);
                return;
            }

            Check(device == "pcm" && provider.WaveFormat.SampleRate == 22050 && provider.WaveFormat.Channels == 1,
                "The streaming output did not use the selected device or input PCM format.");
            started.TrySetResult(true);
            await consume.Task.WaitAsync(token);
            var output = new byte[4 * sizeof(float)];
            Check(provider.Read(output, 0, output.Length) == output.Length
                && ReadSample(output, 0) == 0.25f && ReadSample(output, 1) == -0.25f
                && ReadSample(output, 2) == 0.125f && ReadSample(output, 3) == -0.125f,
                "A PCM chunk boundary was padded, reordered or played with the wrong gain.");
            Check(outputEngine!.Peak == 0.25f && outputEngine.IsAudible, "Playback did not update peak and audibility.");
            Check(provider.Read(output, 0, output.Length) == output.Length && output.All(x => x == 0),
                "A temporary underrun ended the audio stream or returned stale samples.");
            underrun.TrySetResult(true);
            await readTail.Task.WaitAsync(token);
            Check(provider.Read(output, 0, output.Length) == sizeof(float) && ReadSample(output, 0) == 0.25f,
                "The final PCM tail was lost or padded.");
            Check(provider.Read(output, 0, output.Length) == 0, "The output did not end after draining the final chunk.");
            drained.TrySetResult(true);
            await endPlayback.Task.WaitAsync(token);
        });

        var completion = engine.StartStream("one", "pcm", 22050, volume: 0.5f);
        Check(!completion.IsCompleted && !engine.IsAudible, "An empty stream started output before its first chunk.");
        Check(engine.PushStreamChunk("one", Pcm(16384, -16384), false), "First chunk was rejected.");
        await started.Task.WaitAsync(timeout.Token);
        Check(engine.PushStreamChunk("one", Pcm(8192, -8192), false), "Second chunk was rejected.");
        var wav = engine.PlayAsync(AudioPlaybackEngine.TestTone(), "wav");
        consume.TrySetResult(true);
        await underrun.Task.WaitAsync(timeout.Token);
        Check(engine.Peak == 0 && !completion.IsCompleted, "An underrun took the stream out of the playing state.");
        Check(engine.PushStreamChunk("one", Pcm(16384), true), "The final PCM chunk was rejected.");
        Check(!engine.PushStreamChunk("one", Pcm(16384), false), "PCM was accepted after the end marker.");
        readTail.TrySetResult(true);
        await drained.Task.WaitAsync(timeout.Token);
        Check(!completion.IsCompleted && !playedWav.Task.IsCompleted, "Playback completed before the output drained.");
        endPlayback.TrySetResult(true);
        await Task.WhenAll(completion, wav).WaitAsync(timeout.Token);
        Check(playedWav.Task.IsCompletedSuccessfully && engine.Peak == 0
            && !engine.PushStreamChunk("one", Array.Empty<byte>(), true), "Finished playback left live stream state behind.");

        var empty = engine.StartStream("empty", "pcm", 22050);
        Check(engine.PushStreamChunk("empty", Array.Empty<byte>(), true), "An empty end marker was rejected.");
        await empty.WaitAsync(timeout.Token);
        var cancelled = engine.StartStream("cancel", "pcm", 22050);
        engine.CancelStream("cancel");
        var stopped = engine.StartStream("stop", "pcm", 22050);
        engine.Stop();
        foreach (var task in new[] { cancelled, stopped })
        {
            try { await task.WaitAsync(timeout.Token); }
            catch (OperationCanceledException) when (task.IsCanceled) { }
            Check(task.IsCanceled, "Cancel/Stop did not remove a pending stream.");
        }
    }

    private static float ReadSample(byte[] bytes, int index) =>
        BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(index * sizeof(float))));

    private static byte[] Pcm(params short[] samples)
    {
        var bytes = new byte[samples.Length * sizeof(short)];
        for (var i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * sizeof(short)), samples[i]);
        return bytes;
    }
}
