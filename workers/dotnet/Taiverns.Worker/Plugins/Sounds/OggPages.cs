using System.Buffers.Binary;

namespace Taiverns.Worker.Plugins.Sounds;

/// <summary>Writes one stream of packets as Ogg pages (RFC 3533). Every packet fits a page whole, as Opus's do.</summary>
internal sealed class OggPages(Stream file) : IDisposable
{
    private const int HeaderSize = 27, MostSegments = 255, SegmentSize = 255;

    /// <summary>A second of Opus: a player can't begin within a page.</summary>
    private const int MostPackets = 50;

    private const byte First = 2, Last = 4;

    private static readonly uint[] CrcTable = [.. Enumerable.Range(0, 256).Select(value =>
    {
        var crc = (uint)value << 24;
        for (var bit = 0; bit < 8; bit++) crc = (crc << 1) ^ ((crc >> 31) * 0x04C11DB7);
        return crc;
    })];

    private readonly List<byte[]> waiting = [];
    private long position;
    private uint written;

    /// <summary>Writes a packet in a page of its own, as the headers at a file's start are.</summary>
    public void WriteAlone(byte[] packet)
    {
        waiting.Add(packet);
        WritePage(0);
    }

    /// <summary>Adds a packet, after which the stream is at <paramref name="samples"/>.</summary>
    public void Add(byte[] packet, long samples)
    {
        if (waiting.Count == MostPackets || waiting.Append(packet).Sum(Segments) > MostSegments) WritePage(0);
        waiting.Add(packet);
        position = samples;
    }

    /// <summary>Writes the last page, which says that the sound ends at <paramref name="samples"/>, within its last packet.</summary>
    public void End(long samples)
    {
        position = samples;
        WritePage(Last);
    }

    public void Dispose() => file.Dispose();

    /// <summary>A packet takes a segment for each 255 bytes, and one shorter, if empty, that ends it.</summary>
    private static int Segments(byte[] packet) => packet.Length / SegmentSize + 1;

    private void WritePage(byte flags)
    {
        var segments = waiting.SelectMany(packet => Enumerable.Repeat((byte)SegmentSize, Segments(packet) - 1).Append((byte)(packet.Length % SegmentSize))).ToArray();
        byte[] page = [.. new byte[HeaderSize], .. segments, .. waiting.SelectMany(packet => packet)];
        "OggS"u8.CopyTo(page);
        page[5] = (byte)(written == 0 ? flags | First : flags);
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(6), position);
        // The stream's number, which tells apart the streams of a file that has several: always the same, so that the same sound makes the same file.
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(14), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(18), written++);
        page[26] = (byte)segments.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), Crc(page));
        file.Write(page);
        waiting.Clear();
    }

    private static uint Crc(byte[] page) => page.Aggregate(0u, (crc, value) => (crc << 8) ^ CrcTable[(crc >> 24) ^ value]);
}
