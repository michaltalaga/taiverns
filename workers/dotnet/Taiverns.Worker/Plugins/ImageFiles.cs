using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using StbImageSharp;

namespace Taiverns.Worker.Plugins;

/// <summary>An image as rows of interleaved channels: 1 (grey), 3 (RGB) or 4 (RGBA), 8 bits each.</summary>
internal sealed record Picture(int Width, int Height, int Channels, byte[] Pixels);

/// <summary>
/// Reading a job's input images, and writing images as PNGs, for the plugins that take or make pictures. Images are read with
/// StbImageSharp, a C# port of stb_image (the one stable-diffusion.cpp's own programs read with): PNG, JPEG, BMP, GIF, TGA,
/// PSD and HDR. The PNG is written here: a few lines, and its pixels exactly as given (CONTEXT.md, decision 42).
/// </summary>
internal static class ImageFiles
{
    /// <summary>An input image as RGBA, as it is, its transparency kept.</summary>
    public static Picture ReadRgba(FileInfo file)
    {
        ImageResult image;
        try
        {
            using var stream = file.OpenRead();
            image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);
        }
        catch (Exception error) when (error is not IOException)
        {
            throw Fields.Invalid($"An input file isn't an image the plugin reads (PNG, JPEG, BMP, GIF, TGA, PSD or HDR): {error.Message}");
        }
        return new Picture(image.Width, image.Height, 4, image.Data);
    }

    /// <summary>
    /// An input image, as RGB; or as RGBA when it has transparency and <paramref name="keepAlpha"/>, for a model that takes it.
    /// Otherwise its transparent parts are put on white, the background such models were tried with.
    /// </summary>
    public static Picture Read(FileInfo file, bool keepAlpha)
    {
        var image = ReadRgba(file);
        var rgba = image.Pixels;
        var transparent = false;
        for (var index = 3; index < rgba.Length && !transparent; index += 4) transparent = rgba[index] < 255;
        if (transparent && keepAlpha) return new Picture(image.Width, image.Height, 4, rgba);
        var rgb = new byte[image.Width * image.Height * 3];
        for (int from = 0, to = 0; from < rgba.Length; from += 4, to += 3)
        {
            var alpha = rgba[from + 3];
            for (var channel = 0; channel < 3; channel++) rgb[to + channel] = (byte)((rgba[from + channel] * alpha + 255 * (255 - alpha) + 127) / 255);
        }
        return new Picture(image.Width, image.Height, 3, rgb);
    }

    /// <summary>
    /// The image as a lossless PNG, its pixels exactly as given, with <paramref name="metadata"/>, PNG chunks of the engine's
    /// that record how it was made, right after the header, where viewers and the engine read them. Each row is filtered the
    /// way that leaves the smallest differences, as PNG encoders commonly choose.
    /// </summary>
    public static byte[] Png(Picture image, ReadOnlySpan<byte> metadata)
    {
        var colourType = image.Channels switch { 1 => 0, 2 => 4, 3 => 2, 4 => 6, _ => throw new ArgumentException($"An image of {image.Channels} channels can't be a PNG.", nameof(image)) };
        var stride = image.Width * image.Channels;
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            var previous = new byte[stride];
            var candidates = new byte[5][];
            for (var filter = 0; filter < 5; filter++) candidates[filter] = new byte[stride + 1];
            for (var y = 0; y < image.Height; y++)
            {
                var row = image.Pixels.AsSpan(y * stride, stride);
                byte[]? best = null;
                var bestScore = long.MaxValue;
                for (var filter = 0; filter < candidates.Length; filter++)
                {
                    var candidate = candidates[filter];
                    candidate[0] = (byte)filter;
                    var score = 0L;
                    for (var x = 0; x < stride; x++)
                    {
                        int left = x >= image.Channels ? row[x - image.Channels] : 0, up = previous[x], upLeft = x >= image.Channels ? previous[x - image.Channels] : 0;
                        var predicted = filter switch { 0 => 0, 1 => left, 2 => up, 3 => (left + up) / 2, _ => Paeth(left, up, upLeft) };
                        var value = (byte)(row[x] - predicted);
                        candidate[x + 1] = value;
                        score += Math.Abs((int)(sbyte)value);
                    }
                    if (score < bestScore) (best, bestScore) = (candidate, score);
                }
                zlib.Write(best);
                row.CopyTo(previous);
            }
        }

        using var png = new MemoryStream();
        png.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, image.Width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), image.Height);
        header[8] = 8;
        header[9] = (byte)colourType;
        Chunk(png, "IHDR", header);
        png.Write(metadata);
        Chunk(png, "IDAT", compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    /// <summary>
    /// A PNG chunk of text, written whole, to go in <see cref="Png"/>'s metadata: an iTXt, so the text is UTF-8, uncompressed,
    /// with no language. <paramref name="keyword"/> names it, as "parameters" does the settings an image was made with.
    /// </summary>
    public static byte[] TextChunk(string keyword, string text)
    {
        using var chunk = new MemoryStream();
        Chunk(chunk, "iTXt", [.. Encoding.Latin1.GetBytes(keyword), 0, 0, 0, 0, 0, .. Encoding.UTF8.GetBytes(text)]);
        return chunk.ToArray();
    }

    private static int Paeth(int left, int up, int upLeft)
    {
        var estimate = left + up - upLeft;
        int toLeft = Math.Abs(estimate - left), toUp = Math.Abs(estimate - up), toUpLeft = Math.Abs(estimate - upLeft);
        return toLeft <= toUp && toLeft <= toUpLeft ? left : toUp <= toUpLeft ? up : upLeft;
    }

    private static void Chunk(Stream png, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        png.Write(number);
        Span<byte> name = [(byte)type[0], (byte)type[1], (byte)type[2], (byte)type[3]];
        png.Write(name);
        png.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~Crc(Crc(uint.MaxValue, name), data));
        png.Write(number);
    }

    private static readonly uint[] crcTable = Enumerable.Range(0, 256).Select(index =>
    {
        var value = (uint)index;
        for (var bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
        return value;
    }).ToArray();

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var value in data) crc = crcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
