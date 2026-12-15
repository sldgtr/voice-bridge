using System.Globalization;

namespace VoiceBridge.Client;

internal sealed class VoiceSampleBuffer
{
    private const int Rate = SpeechSegmenter.SampleRate;
    private const int Capacity = 25 * Rate;
    private const int Minimum = 5 * Rate;
    private const int Target = 10 * Rate;
    private const int Maximum = 15 * Rate;
    private const int Gap = 150 * Rate / 1000;
    private readonly object sync = new();
    private readonly Queue<short[]> phrases = new();
    private int length;

    public double Seconds
    {
        get { lock (sync) return Math.Round((double)length / Rate, 1); }
    }

    public bool Add(short[] phrase)
    {
        if (phrase.Length < 8 * Rate / 10) return false;
        var retained = phrase.AsSpan(Math.Max(0, phrase.Length - Capacity)).ToArray();
        lock (sync)
        {
            while (length + retained.Length > Capacity) length -= phrases.Dequeue().Length;
            phrases.Enqueue(retained);
            length += retained.Length;
        }
        return true;
    }

    public short[] Stitch()
    {
        short[][] snapshot;
        lock (sync)
        {
            if (length < Minimum)
            {
                var seconds = Math.Min(4.9, (double)length / Rate).ToString("F1", CultureInfo.InvariantCulture);
                throw new InvalidOperationException($"已缓存的对方语音不足 5 秒（当前 {seconds} 秒），请等对方多说几句后再点提取。");
            }
            snapshot = phrases.ToArray();
        }

        var selected = new Stack<(short[] Phrase, int Length)>();
        var total = 0;
        var voiced = 0;
        for (var i = snapshot.Length - 1; i >= 0 && voiced < Target; i--)
        {
            var gap = total == 0 ? 0 : Gap;
            var take = Math.Min(snapshot[i].Length, Maximum - total - gap);
            if (take <= 0) break;
            selected.Push((snapshot[i], take));
            voiced += take;
            total += take + gap;
        }
        var output = new short[total];
        var position = 0;
        foreach (var (phrase, count) in selected)
        {
            phrase.AsSpan(phrase.Length - count).CopyTo(output.AsSpan(position));
            position += count + Gap;
        }
        return output;
    }
}
