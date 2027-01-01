using System.Buffers.Binary;
using Concentus;
using Concentus.Enums;
using EggEncoder.Pcm;

namespace Taiverns.Worker.Plugins.Sounds;

/// <summary>
/// Writes an Ogg Opus file (RFC 7845) that plays exactly as long as the sound given, so that a loop has no gap: its header
/// says how many samples the encoder adds before the sound, and its last page where the sound ends within the last packet.
/// </summary>
internal sealed class OpusFile : IDisposable
{
    /// <summary>The rate Opus keeps a sound at; one at another is resampled.</summary>
    public const int SampleRate = 48_000;

    /// <summary>Samples of each channel in a packet: 20 ms, Opus's usual.</summary>
    private const int PacketSamples = SampleRate / 50;

    /// <summary>128 kbit/s in stereo, where few hear a difference.</summary>
    private const int BitsPerSecondPerChannel = 64_000;

    private const int MostPacketBytes = 1275;

    private readonly int channels, sampleRate, bitsPerSample;
    private readonly OggPages pages;
    private readonly IOpusEncoder encoder;
    private readonly ResamplingTransform resampler;
    private readonly float[] packet;
    private int filled;
    private long samples, packets;

    static OpusFile() => OpusCodecFactory.AttemptToUseNativeLibrary = false;

    public OpusFile(Stream file, int channels, int sampleRate, int bitsPerSample)
    {
        (this.channels, this.sampleRate, this.bitsPerSample) = (channels, sampleRate, bitsPerSample);
        pages = new OggPages(file);
        encoder = OpusCodecFactory.CreateEncoder(SampleRate, channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        encoder.Bitrate = BitsPerSecondPerChannel * channels;
        resampler = new ResamplingTransform(sampleRate, SampleRate, channels);
        packet = new float[PacketSamples * channels];
        pages.WriteAlone(Head());
        pages.WriteAlone(Tags());
    }

    /// <summary>Takes <paramref name="count"/> samples of each channel, the channels' one after another.</summary>
    public void Write(int[] block, int count)
    {
        var (resampled, frames) = resampler.Apply(block, count, channels, sampleRate, bitsPerSample);
        Encode(resampled, frames);
    }

    public void Finish()
    {
        var (rest, frames) = resampler.Flush();
        Encode(rest, frames);
        var end = encoder.Lookahead + samples;
        while (packets * PacketSamples < end) EncodePacket();
        pages.End(end);
    }

    public void Dispose()
    {
        encoder.Dispose();
        pages.Dispose();
    }

    private void Encode(int[] block, int frames)
    {
        var scale = 1f / (1L << (bitsPerSample - 1));
        foreach (var sample in block.AsSpan(0, frames * channels))
        {
            packet[filled++] = sample * scale;
            if (filled == packet.Length) EncodePacket();
        }
        samples += frames;
    }

    /// <summary>Encodes the samples waiting, with silence after them where they don't fill a packet.</summary>
    private void EncodePacket()
    {
        packet.AsSpan(filled).Clear();
        filled = 0;
        var bytes = new byte[MostPacketBytes];
        var size = encoder.Encode(packet, PacketSamples, bytes, bytes.Length);
        packets++;
        pages.Add(bytes[..size], packets * PacketSamples);
    }

    private byte[] Head()
    {
        var head = new byte[19];
        "OpusHead"u8.CopyTo(head);
        head[8] = 1;
        head[9] = (byte)channels;
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), (ushort)encoder.Lookahead);
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(12), sampleRate);
        return head;
    }

    /// <summary>The comments a file must have: the encoder's name, and none of ours.</summary>
    private static byte[] Tags()
    {
        var encoder = "Concentus"u8;
        var tags = new byte[16 + encoder.Length];
        "OpusTags"u8.CopyTo(tags);
        BinaryPrimitives.WriteInt32LittleEndian(tags.AsSpan(8), encoder.Length);
        encoder.CopyTo(tags.AsSpan(12));
        return tags;
    }
}
