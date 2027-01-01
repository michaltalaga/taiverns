using System.Text.Json.Nodes;
using EggEncoder.Codecs.Flac;
using EggEncoder.Codecs.Mp3;
using EggEncoder.Codecs.Wav;

namespace Taiverns.Worker.Plugins.Sounds;

/// <summary>A format a sound can be handed back in, whatever made it: an engine gives a WAV, and this writes it as its own file.</summary>
internal interface ISoundFormat
{
    /// <summary>The word a todo asks for the format with, which is also the extension of its files.</summary>
    string Name { get; }

    void Write(byte[] wav, FileInfo to);
}

/// <summary>The formats the worker can write (CONTEXT.md, decision 87), and reading which one a todo asks for.</summary>
internal static class SoundFormats
{
    /// <summary>As the engine gives it, and what a sound comes in when nothing says.</summary>
    public static ISoundFormat Wav { get; } = new WavFormat();

    public static IReadOnlyList<ISoundFormat> All { get; } = [Wav, new FlacFormat(), new Mp3Format(), new OpusFormat()];

    /// <summary>The format a setting names; null where it isn't given.</summary>
    public static ISoundFormat? Read(JsonObject fields, string key, string what)
    {
        if (Fields.Text(fields, key, what) is not { } name) return null;
        return All.FirstOrDefault(format => format.Name == name) ?? throw Fields.Invalid($"{key} in {what} must be one of {string.Join(", ", All.Select(format => format.Name))}, not {name}.");
    }
}

internal sealed class WavFormat : ISoundFormat
{
    public string Name => "wav";

    public void Write(byte[] wav, FileInfo to) => File.WriteAllBytes(to.FullName, wav);
}

/// <summary>Every sample as it was, in less space.</summary>
internal sealed class FlacFormat : ISoundFormat
{
    public string Name => "flac";

    public void Write(byte[] wav, FileInfo to)
    {
        using var sound = WavReader.Open(new MemoryStream(wav));
        using var file = FlacEncoder.OpenSession(to.FullName, sound.Channels, sound.BitsPerSample, sound.SampleRate);
        sound.ReadAll(file.WriteInterleavedSamples);
        file.Finish();
    }
}

internal sealed class Mp3Format : ISoundFormat
{
    /// <summary>192 kbit/s in stereo, where few hear a difference.</summary>
    private const int KilobitsPerChannel = 96;

    public string Name => "mp3";

    public void Write(byte[] wav, FileInfo to)
    {
        using var sound = WavReader.Open(new MemoryStream(wav));
        using var file = Mp3Encoder.OpenSession(to.FullName, sound.Channels, sound.SampleRate, sound.BitsPerSample, KilobitsPerChannel * sound.Channels);
        sound.ReadAll(file.WriteInterleavedSamples);
        file.Finish();
    }
}

internal sealed class OpusFormat : ISoundFormat
{
    public string Name => "opus";

    public void Write(byte[] wav, FileInfo to)
    {
        using var sound = WavReader.Open(new MemoryStream(wav));
        using var file = new OpusFile(to.Create(), sound.Channels, sound.SampleRate, sound.BitsPerSample);
        sound.ReadAll(file.Write);
        file.Finish();
    }
}

internal static class WavReading
{
    private const int FramesAtOnce = 4096;

    /// <summary>Hands over all of a WAV's samples, a block at a time, the channels' one after another, with how many each channel has.</summary>
    public static void ReadAll(this WavReader sound, Action<int[], int> take)
    {
        var block = new int[FramesAtOnce * sound.Channels];
        while (sound.ReadInterleavedSamples(block, FramesAtOnce) is > 0 and var frames) take(block, frames);
    }
}
