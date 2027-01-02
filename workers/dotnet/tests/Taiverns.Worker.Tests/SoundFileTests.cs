using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.Sounds;

namespace Taiverns.Worker.Tests;

public sealed class SoundFileTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-sound-file-");

    public void Dispose() => folder.Delete(recursive: true);

    private FileInfo Brought(byte[] bytes)
    {
        var file = new FileInfo(Path.Combine(folder.FullName, "a-hash"));
        File.WriteAllBytes(file.FullName, bytes);
        return file;
    }

    private byte[] Read(byte[] file, int mostSeconds = 60) => SoundFile.ReadAsWav(Brought(file), "The song", mostSeconds, folder);

    [Theory]
    [InlineData("wav")]
    [InlineData("flac")]
    [InlineData("mp3")]
    [InlineData("opus")]
    public void A_sound_is_read_whole_in_any_format_by_what_it_holds_not_by_its_name(string format)
    {
        var (seconds, rate) = (2.5, 48_000);

        var wav = Wav.Read(Read(SoundFormatsTests.Written(SoundFormats.All.Single(other => other.Name == format), WavTests.Made(rate, 2, seconds))));

        Assert.Equal((rate, 2), (wav.SampleRate, wav.Channels));
        // An encoder of a format that loses some adds a little silence at the ends.
        Assert.InRange(wav.Seconds, seconds, seconds + 0.1);
        Assert.Equal(["a-hash"], folder.EnumerateFiles().Select(file => file.Name));
    }

    [Fact]
    public void A_wavs_samples_are_kept_as_they_are()
    {
        var wav = WavTests.Made(44_100, 2, [1, -2, 300, -400, short.MaxValue, short.MinValue]);

        Assert.Equal(wav[^12..], Read(wav)[^12..]);
    }

    [Fact]
    public void A_sound_may_be_as_long_as_the_engine_takes_and_no_longer()
    {
        Assert.Equal(3, Wav.Read(Read(WavTests.Made(8_000, 1, 3), mostSeconds: 3)).Seconds);
        foreach (var tooLong in new[] { 3.5, 10 })
            Assert.Equal(Fields.Invalid("").Code, Assert.Throws<PluginException>(() => Read(WavTests.Made(8_000, 1, tooLong), mostSeconds: 3)).Code);
    }

    [Theory]
    [InlineData("not a sound")]
    [InlineData("")]
    [InlineData("RIFF\0\0\0\0WAVE")]
    [InlineData("fLaC and then nothing of a FLAC")]
    public void What_isnt_a_sound_or_is_a_broken_one_fails_as_invalid_input_and_leaves_nothing_behind(string file)
    {
        Assert.Equal(Fields.Invalid("").Code, Assert.Throws<PluginException>(() => Read(System.Text.Encoding.Latin1.GetBytes(file))).Code);
        Assert.Equal(["a-hash"], folder.EnumerateFiles().Select(other => other.Name));
    }
}
