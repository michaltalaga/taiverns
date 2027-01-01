using EggEncoder.Codecs;
using EggEncoder.Codecs.Wav;
using EggEncoder.Waveform;

namespace Taiverns.Worker.Plugins.LlamaCpp;

/// <summary>A line of a recording: the model's take, how loud it is to be, in LUFS, and the silence before it, null for the natural gap between two lines.</summary>
internal sealed record RecordedLine(Take Take, double Loudness, double? Pause = null);

/// <summary>
/// Joins the lines of a script into one recording (CONTEXT.md, decision 90): each cut to its sound, brought to its loudness,
/// and set apart from the one before it by the pause asked for, from the end of one sound to the beginning of the next.
/// </summary>
internal static class Recording
{
    /// <summary>The seconds between two lines with no pause asked for.</summary>
    public const double Gap = 0.4;

    /// <summary>The seconds kept of what is before a line's sound and after it, its breath and its echo, and of them, those it fades in and out over.</summary>
    private const double Lead = 0.03, Tail = 0.15, Fade = 0.01;

    /// <summary>The least that a loudness can be measured of, in seconds.</summary>
    private const double LeastMeasured = 0.5;

    private const int Bits = 16;

    /// <summary>How loud a sample may be before it is rounded off, of the loudest it can be: a shout's peaks would be cut flat otherwise.</summary>
    private const double Knee = 0.8;

    /// <summary>The recording's WAV, 16-bit, in one channel. <paramref name="end"/> is the silence after the last line, in seconds.</summary>
    public static byte[] Join(IReadOnlyList<RecordedLine> lines, double end)
    {
        var rate = lines[0].Take.SampleRate;
        if (lines.Any(line => line.Take.SampleRate != rate)) throw new ArgumentException("The lines of a recording are at one sample rate.", nameof(lines));
        var samples = new List<int>();
        // What the recording ends with after the last line's sound: part of the pause that comes next.
        var after = 0;
        foreach (var (take, loudness, pause) in lines)
        {
            var from = Math.Max(0, take.Start - Count(Lead, rate));
            var to = Math.Min(take.Samples.Length, take.End + Count(Tail, rate));
            AddSilence(samples, Count(pause ?? (samples.Count == 0 ? 0 : Gap), rate) - after - (take.Start - from));
            samples.AddRange(Levelled(take.Samples.AsSpan(from, to - from), loudness, rate));
            after = to - take.End;
        }
        AddSilence(samples, Count(end, rate) - after);
        return ToWav([.. samples], rate);
    }

    private static int Count(double seconds, int rate) => (int)Math.Round(seconds * rate);

    private static void AddSilence(List<int> samples, int count) => samples.AddRange(Enumerable.Repeat(0, Math.Max(0, count)));

    /// <summary>A line's samples, as loud as asked, fading in and out at its ends.</summary>
    private static int[] Levelled(ReadOnlySpan<short> line, double loudness, int rate)
    {
        var gain = LoudnessOf(line, rate) is { } now && double.IsFinite(now) ? Math.Pow(10, (loudness - now) / 20) : 1;
        var fade = Count(Fade, rate);
        var levelled = new int[line.Length];
        for (var i = 0; i < line.Length; i++)
        {
            var edge = Math.Min(1, (double)Math.Min(i, line.Length - 1 - i) / fade);
            levelled[i] = (int)Math.Round(Rounded(line[i] * gain * edge / -short.MinValue) * short.MaxValue);
        }
        return levelled;
    }

    /// <summary>A sample as it is up to the knee, and above it rounded off towards the loudest there is, which it never reaches.</summary>
    private static double Rounded(double sample)
    {
        var size = Math.Abs(sample);
        return size <= Knee ? sample : Math.Sign(sample) * (Knee + (1 - Knee) * Math.Tanh((size - Knee) / (1 - Knee)));
    }

    /// <summary>How loud samples are, in LUFS (ITU-R BS.1770), a line too short to measure with silence after it.</summary>
    internal static double? LoudnessOf(ReadOnlySpan<short> samples, int rate)
    {
        var measured = new int[Math.Max(samples.Length, Count(LeastMeasured, rate))];
        for (var i = 0; i < samples.Length; i++) measured[i] = samples[i];
        var meter = new WaveformCalculator(measured.Length, channels: 1, bitsPerSample: Bits, windowCount: 1, sampleRate: rate);
        meter.AddBlock(measured);
        return meter.GetIntegratedLoudness();
    }

    private static byte[] ToWav(int[] samples, int rate)
    {
        using var wav = new MemoryStream();
        using (var writer = WavWriter.Create(wav, 1, rate, Bits, samples.Length, WavSampleFormat.Integer, null))
        {
            writer.WriteInterleavedSamples(samples, samples.Length);
            writer.Finish();
        }
        return wav.ToArray();
    }
}
