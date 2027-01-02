using EggEncoder.Codecs;
using EggEncoder.Media;
using EggEncoder.Pcm;

namespace Taiverns.Worker.Plugins.Sounds;

/// <summary>
/// Reads a sound a todo brings, in any format people keep music in (CONTEXT.md, decision 94), for an engine that reads few:
/// it is handed on as a WAV.
/// </summary>
internal static class SoundFile
{
    /// <summary>The most a sound's file may take: ten minutes of 24-bit stereo at 48 kHz fit in it.</summary>
    private const int MostMegabytes = 200;

    /// <summary>
    /// The sound of <paramref name="file"/>, <paramref name="what"/> ("The song"), as a WAV of 16 bits at its own sample rate.
    /// What isn't a sound, or one longer than <paramref name="mostSeconds"/>, fails the todo. What it is read through is
    /// written in <paramref name="folder"/>, and deleted.
    /// </summary>
    public static byte[] ReadAsWav(FileInfo file, string what, int mostSeconds, DirectoryInfo folder)
    {
        if (file.Length > MostMegabytes * 1024L * 1024) throw Fields.Invalid($"{what} is over {MostMegabytes} MB: send it as an MP3 or an M4A.");
        var sound = Decode(file, what, mostSeconds, folder);
        if (sound.FrameCount == 0) throw Fields.Invalid($"{what} has no sound in it.");
        if (sound.Duration.TotalSeconds > mostSeconds) throw Fields.Invalid($"{what} is longer than {mostSeconds / 60} minutes, the most the model takes.");
        return Wav.Write([.. sound.ToInt16().Select(sample => (int)sample)], sound.Channels, sound.SampleRate);
    }

    /// <summary>The sound, or its first second over <paramref name="mostSeconds"/>: hours of it, which a small file may hold, would fill the RAM.</summary>
    private static PcmAudio Decode(FileInfo file, string what, int mostSeconds, DirectoryInfo folder)
    {
        var format = MediaFormatSniffer.DetectExtension(file.FullName) ?? throw Fields.Invalid($"{what} isn't a sound the peon can read: send a WAV, FLAC, MP3, M4A, Ogg Vorbis or Opus.");
        // A todo's files are named by their hashes, and the package goes by a file's extension.
        var (named, start) = (Path.Combine(folder.FullName, $"brought{format}"), Path.Combine(folder.FullName, "brought-start.wav"));
        try
        {
            file.CopyTo(named, overwrite: true);
            AudioCutter.Cut(named, start, 0, mostSeconds + 1);
            return PcmAudio.Decode(start);
        }
        // The package's decoders each fail in ways of their own on a file that is broken, or kept in a way they don't know.
        catch (Exception error) when (error is InvalidDataException or NotSupportedException or FormatException or ArgumentException or IndexOutOfRangeException or EndOfStreamException)
        {
            throw Fields.Invalid($"{what} couldn't be read: {error.Message}");
        }
        finally
        {
            File.Delete(named);
            File.Delete(start);
        }
    }
}
