using EggEncoder.Codecs.Wav;

namespace Taiverns.Worker.Plugins.LlamaCpp;

/// <summary>
/// One try of the model's at a line: its WAV, its samples, of 16 bits in one channel, and where in them the sound begins and
/// ends, the near silence the model leaves around it aside.
/// </summary>
internal sealed class Take
{
    /// <summary>The steps the sound's beginning and end are looked for in, a second's hundredth each.</summary>
    private const int StepsPerSecond = 100;

    /// <summary>What counts as sound: a step this loud, of the loudest step's loudness.</summary>
    private const double SoundOfLoudest = 0.03;

    /// <summary>The loudest step of a take with nothing in it, of the loudest a sample can be: some -50 dB.</summary>
    private const double NearSilence = 0.003;

    private Take(byte[] wav, short[] samples, int sampleRate)
    {
        Wav = wav;
        Samples = samples;
        SampleRate = sampleRate;
        var step = Math.Max(1, sampleRate / StepsPerSecond);
        var loudness = samples.Chunk(step).Select(part => Math.Sqrt(part.Average(sample => (double)sample * sample)) / -short.MinValue).ToList();
        var loudest = loudness.DefaultIfEmpty(0).Max();
        Silent = loudest < NearSilence;
        if (Silent) return;
        Start = loudness.FindIndex(loud => loud >= loudest * SoundOfLoudest) * step;
        End = Math.Min(samples.Length, (loudness.FindLastIndex(loud => loud >= loudest * SoundOfLoudest) + 1) * step);
    }

    public byte[] Wav { get; }

    public short[] Samples { get; }

    public int SampleRate { get; }

    /// <summary>Whether the model said nothing.</summary>
    public bool Silent { get; }

    /// <summary>Where the sound begins, and where it ends, among the samples.</summary>
    public int Start { get; }

    public int End { get; }

    public double SoundSeconds => (double)(End - Start) / SampleRate;

    /// <summary>Throws <see cref="InvalidDataException"/> for what isn't a WAV of speech, 16-bit and in one channel.</summary>
    public static Take Read(byte[] wav)
    {
        Plugins.Wav.Read(wav);
        using var reader = WavReader.Open(new MemoryStream(wav));
        if (reader is not { Channels: 1, BitsPerSample: 16, IsFloatFormat: false }) throw new InvalidDataException($"it has {reader.Channels} channels of {reader.BitsPerSample} bits, and speech is one of 16.");
        var samples = new int[reader.TotalSamples];
        var read = reader.ReadInterleavedSamples(samples, samples.Length);
        return new Take(wav, [.. samples.Take(read).Select(sample => (short)sample)], reader.SampleRate);
    }
}
