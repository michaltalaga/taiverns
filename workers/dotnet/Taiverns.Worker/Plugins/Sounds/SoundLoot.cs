using System.Text.Json.Nodes;

namespace Taiverns.Worker.Plugins.Sounds;

/// <summary>What a todo that makes a sound hands back: the sound's file, and the output that says what it is.</summary>
internal static class SoundLoot
{
    /// <summary>Writes the WAV that <paramref name="program"/> answered with, in the format asked for, as <paramref name="name"/> in the todo's folder.</summary>
    public static (FileInfo File, JsonObject Output) Write(byte[] wav, ISoundFormat format, string name, DirectoryInfo folder, string program)
    {
        WavSound sound;
        try { sound = Wav.Read(wav); }
        catch (InvalidDataException error) { throw new PluginException($"{program} answered with what isn't a sound: {error.Message}", "generationFailed"); }
        var file = new FileInfo(Path.Combine(folder.FullName, $"{name}.{format.Name}"));
        format.Write(wav, file);
        return (file, new JsonObject { ["seconds"] = Math.Round(sound.Seconds, 3), ["sampleRate"] = sound.SampleRate, ["channels"] = sound.Channels });
    }
}
