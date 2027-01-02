using System.Buffers.Binary;
using EggEncoder.Codecs;
using EggEncoder.Codecs.Wav;

namespace Taiverns.Worker.Plugins;

/// <summary>What a WAV's header says of its sound: how many samples a second, in how many channels, and how long it is.</summary>
internal sealed record WavSound(int SampleRate, int Channels, double Seconds);

/// <summary>Reading a WAV's header, and writing a WAV: a RIFF file whose chunks say how its samples are kept (<c>fmt </c>) and hold them (<c>data</c>).</summary>
internal static class Wav
{
    private const int RiffHeader = 12, ChunkHeader = 8, FormatSize = 16;

    private const int WrittenBits = 16;

    /// <summary>Throws <see cref="InvalidDataException"/> for what isn't a WAV, or one without sound.</summary>
    public static WavSound Read(ReadOnlySpan<byte> wav)
    {
        if (wav.Length < RiffHeader || !wav[..4].SequenceEqual("RIFF"u8) || !wav[8..12].SequenceEqual("WAVE"u8)) throw new InvalidDataException("it doesn't begin as a WAV does.");
        (int SampleRate, int Channels, int BytesPerSecond)? format = null;
        for (long at = RiffHeader; at + ChunkHeader <= wav.Length;)
        {
            var chunk = wav[(int)at..];
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            var content = chunk[ChunkHeader..];
            if (chunk[..4].SequenceEqual("fmt "u8) && content.Length >= FormatSize)
                format = (BinaryPrimitives.ReadInt32LittleEndian(content[4..]), BinaryPrimitives.ReadUInt16LittleEndian(content[2..]), BinaryPrimitives.ReadInt32LittleEndian(content[8..]));
            else if (chunk[..4].SequenceEqual("data"u8))
            {
                if (format is not { SampleRate: > 0, Channels: > 0, BytesPerSecond: > 0 } sound) throw new InvalidDataException("it doesn't say how its samples are kept.");
                var bytes = Math.Min(size, content.Length);
                return bytes > 0 ? new WavSound(sound.SampleRate, sound.Channels, (double)bytes / sound.BytesPerSecond) : throw new InvalidDataException("it has no samples.");
            }
            // A chunk of an odd size is followed by a byte that fills it up.
            at += ChunkHeader + size + size % 2;
        }
        throw new InvalidDataException("it has no samples.");
    }

    /// <summary>A WAV of samples of 16 bits, the channels' one after another.</summary>
    public static byte[] Write(int[] samples, int channels, int sampleRate)
    {
        using var wav = new MemoryStream();
        var frames = samples.Length / channels;
        using (var writer = WavWriter.Create(wav, channels, sampleRate, WrittenBits, frames, WavSampleFormat.Integer, null))
        {
            writer.WriteInterleavedSamples(samples, frames);
            writer.Finish();
        }
        return wav.ToArray();
    }
}
