using System.Buffers.Binary;
using System.Text.Json.Nodes;
using EggEncoder;
using EggEncoder.Codecs;
using EggEncoder.Codecs.Flac;
using EggEncoder.Codecs.Mp3;
using EggEncoder.Codecs.Opus;
using Microsoft.Extensions.Logging.Abstractions;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.Sounds;

namespace Taiverns.Worker.Tests;

public sealed class SoundFormatsTests
{
    private delegate void Decoder(Stream file, AudioBlockDecodedCallback take);

    /// <summary>How each format but WAV is read back: the packages' own decoders.</summary>
    private static readonly IReadOnlyDictionary<string, Decoder> Decoders = new Dictionary<string, Decoder>
    {
        ["flac"] = (file, take) => FlacDecoder.Decode(file, take),
        ["mp3"] = (file, take) => Mp3Decoder.Decode(file, take),
        ["opus"] = (file, take) => OpusDecoder.Decode(file, take),
    };

    /// <summary>A chord, each channel at pitches of its own, so that a channel lost or swapped is heard.</summary>
    private static short[] Chord(int sampleRate, int channels, int frames) =>
        [.. from frame in Enumerable.Range(0, frames) from channel in Enumerable.Range(0, channels) select (short)(8000 * (Math.Sin(Math.Tau * 220 * (channel + 1) * frame / sampleRate) + Math.Sin(Math.Tau * 1250 * (channel + 1) * frame / sampleRate)))];

    /// <summary>A WAV's sound as a file of the format.</summary>
    internal static byte[] Written(ISoundFormat format, byte[] wav)
    {
        var folder = Directory.CreateTempSubdirectory("taiverns-sounds-");
        try
        {
            var file = new FileInfo(Path.Combine(folder.FullName, "sound"));
            format.Write(wav, file);
            return File.ReadAllBytes(file.FullName);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static byte[] Written(string format, byte[] wav) => Written(SoundFormats.All.Single(other => other.Name == format), wav);

    private static short[] Decoded(string format, byte[] file)
    {
        var samples = new List<short>();
        Decoders[format](new MemoryStream(file), (block, _, _, _, _) =>
        {
            foreach (var sample in block) samples.Add((short)sample);
        });
        return [.. samples];
    }

    /// <summary>How far above what was lost the sound is, in decibels.</summary>
    private static double Likeness(short[] sound, IEnumerable<short> other) => 10 * Math.Log10(sound.Sum(sample => Math.Pow(sample, 2)) / sound.Zip(other, (one, two) => Math.Pow(one - two, 2)).Sum());

    [Fact]
    public void Wav_is_what_the_engine_gave_byte_for_byte()
    {
        var wav = WavTests.Made(44_100, 2, Chord(44_100, 2, 1000), "odd");

        Assert.Equal(wav, Written("wav", wav));
    }

    [Theory]
    [InlineData(44_100, 2)]
    [InlineData(48_000, 1)]
    public void Flac_keeps_every_sample(int sampleRate, int channels)
    {
        var chord = Chord(sampleRate, channels, 54_321);

        Assert.Equal(chord, Decoded("flac", Written("flac", WavTests.Made(sampleRate, channels, chord))));
    }

    [Theory]
    [InlineData(44_100, 2)]
    [InlineData(48_000, 1)]
    public async Task Mp3_sounds_the_same_and_says_where_it_begins_and_ends_to_the_sample(int sampleRate, int channels)
    {
        // What a decoder adds before a sound, beyond what the file says its encoder did.
        const int decoderDelay = 529;
        var chord = Chord(sampleRate, channels, 54_321);

        var file = Written("mp3", WavTests.Made(sampleRate, channels, chord));

        var heard = Decoded("mp3", file);
        var said = await new NativeEncoder(NullLogger<NativeEncoder>.Instance, enableLogging: false).Probe(new MemoryStream(file), AudioFormat.Mp3);
        Assert.Equal(chord.Length, heard.Length - (said.EncoderDelaySamples + said.EncoderPaddingSamples) * channels);
        Assert.True(Likeness(chord, heard.Skip((said.EncoderDelaySamples!.Value + decoderDelay) * channels)) > 20);
    }

    /// <summary>Sounds that end within a packet, at its end, and so near it that what the encoder adds needs another.</summary>
    [Theory]
    [InlineData(44_100, 2, 54_321)]
    [InlineData(48_000, 1, 960 * 60)]
    [InlineData(48_000, 2, 960 * 60 - 1)]
    [InlineData(48_000, 2, 1)]
    public void Opus_sounds_the_same_and_says_where_it_ends_to_the_sample(int sampleRate, int channels, int frames)
    {
        var file = Written("opus", WavTests.Made(sampleRate, channels, Chord(sampleRate, channels, frames)));

        var expected = Chord(OpusFile.SampleRate, channels, (int)Math.Round((double)frames * OpusFile.SampleRate / sampleRate));
        var before = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(file.AsSpan().IndexOf("OpusHead"u8) + 10));
        var end = BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(file.AsSpan().LastIndexOf("OggS"u8) + 6));
        Assert.Equal(expected.Length / channels, end - before);
        var heard = Decoded("opus", file);
        Assert.True(heard.Length >= expected.Length);
        if (frames > 1) Assert.True(Likeness(expected, heard) > 20);
    }

    [Fact]
    public void Each_format_but_wav_takes_less_space_and_the_same_sound_makes_the_same_file()
    {
        var wav = WavTests.Made(44_100, 2, Chord(44_100, 2, 44_100));

        foreach (var format in Decoders.Keys)
        {
            var file = Written(format, wav);
            Assert.True(file.Length < wav.Length);
            Assert.Equal(file, Written(format, wav));
        }
    }

    [Fact]
    public void A_todo_asks_for_a_format_by_its_name()
    {
        static ISoundFormat? Asked(string? name) => SoundFormats.Read(new JsonObject { ["format"] = name }, "format", "the input");

        Assert.All(SoundFormats.All, format => Assert.Same(format, Asked(format.Name)));
        Assert.Null(Asked(null));
        Assert.Equal(Fields.Invalid("").Code, Assert.Throws<PluginException>(() => Asked("aiff")).Code);
    }
}
