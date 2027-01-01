namespace Taiverns.Worker.Plugins.LlamaCpp;

/// <summary>A recording of the voice to speak with, which a todo brings as its file.</summary>
internal static class VoiceRecording
{
    /// <summary>The most a recording may take: minutes of it, where the model hears the first 30 seconds.</summary>
    private const int MostMegabytes = 20;

    public static byte[] Read(FileInfo file)
    {
        if (file.Length > MostMegabytes * 1024L * 1024) throw Fields.Invalid($"The voice's recording is over {MostMegabytes} MB: the model hears its first 30 seconds alone.");
        var bytes = File.ReadAllBytes(file.FullName);
        return CanBeRead(bytes) ? bytes : throw Fields.Invalid("The voice's recording must be a WAV, a FLAC or an MP3.");
    }

    /// <summary>Whether a file begins as one of the formats llama.cpp reads a voice from.</summary>
    private static bool CanBeRead(ReadOnlySpan<byte> file) =>
        (file.StartsWith("RIFF"u8) && file.Length >= 12 && file[8..12].SequenceEqual("WAVE"u8))
        || file.StartsWith("fLaC"u8)
        || file.StartsWith("ID3"u8)
        || (file.Length >= 2 && file[0] == 0xFF && (file[1] & 0xE0) == 0xE0);
}
