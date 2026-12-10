namespace Taiverns.Worker.Plugins.Onnx;

/// <summary>
/// Pictures stretched to a network's input, and what comes out shrunk back to the picture's size, each step done as the
/// tools a matting network is commonly run with do it, so that a peon's matte is theirs (CONTEXT.md, decision 52).
/// </summary>
internal static class Resampling
{
    /// <summary>
    /// The picture, of 4 channels (RGBA), stretched to a square of <paramref name="size"/> over <paramref name="fill"/>, as RGB,
    /// the way Skia draws an image into a rectangle with Mitchell's cubic filter (B = C = 1/3):
    /// <list type="bullet">
    /// <item>each of the picture's colours is first held as Skia holds a picture with transparency: premultiplied by its alpha
    /// to 8 bits, and divided back by it. A clear pixel's colour is black whatever its file holds, and a faint one's is as
    /// fine as its alpha;</item>
    /// <item>each pixel's centre is mapped back onto the picture, and the 4 by 4 pixels round it are weighed by the cubic, the
    /// picture's edge repeated beyond it;</item>
    /// <item>the colour is clamped to 0..1, as the cubic overshoots, then laid over the fill by its alpha;</item>
    /// <item>and rounded to 8 bits, halves up.</item>
    /// </list>
    /// The picture's shape is not kept: a network that takes a square sees every picture as one.
    /// </summary>
    public static byte[] Stretch(Picture picture, int size, byte[] fill)
    {
        if (picture.Channels != 4) throw new ArgumentException("The picture must be RGBA.", nameof(picture));
        var (width, height, pixels) = (picture.Width, picture.Height, picture.Pixels);
        float[] background = [Unit[fill[0]], Unit[fill[1]], Unit[fill[2]]];
        var (columns, columnWeights) = Taps(width, size);
        var (rows, rowWeights) = Taps(height, size);
        var stretched = new byte[size * size * 3];
        Parallel.For(0, size, y =>
        {
            Span<float> colour = stackalloc float[4];
            for (var x = 0; x < size; x++)
            {
                colour.Clear();
                for (var j = 0; j < 4; j++)
                {
                    var row = rows[y * 4 + j] * width;
                    var rowWeight = rowWeights[y * 4 + j];
                    for (var i = 0; i < 4; i++)
                    {
                        var weight = columnWeights[x * 4 + i] * rowWeight;
                        var at = (row + columns[x * 4 + i]) * 4;
                        var shown = pixels[at + 3] * 256;
                        for (var channel = 0; channel < 3; channel++) colour[channel] += weight * Held[shown + pixels[at + channel]];
                        colour[3] += weight * Unit[pixels[at + 3]];
                    }
                }
                var alpha = Math.Clamp(colour[3], 0f, 1f);
                var to = (y * size + x) * 3;
                for (var channel = 0; channel < 3; channel++) stretched[to + channel] = Byte(Math.Clamp(colour[channel], 0f, 1f) * alpha + background[channel] * (1 - alpha));
            }
        });
        return stretched;
    }

    /// <summary>
    /// A plane of values at another size, each value the average of the area it covers: across first, then down, each
    /// summed in doubles and kept as floats between.
    /// </summary>
    public static float[] ByArea(float[] values, int width, int height, int toWidth, int toHeight)
    {
        var across = new float[toWidth * height];
        double scaleX = (double)width / toWidth, scaleY = (double)height / toHeight;
        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < toWidth; x++)
            {
                double from = x * scaleX, to = (x + 1) * scaleX, sum = 0;
                for (var i = (int)from; i < Math.Min(width, (int)Math.Ceiling(to)); i++) sum += values[y * width + i] * (Math.Min(to, i + 1) - Math.Max(from, i));
                across[y * toWidth + x] = (float)(sum / scaleX);
            }
        });
        var result = new float[toWidth * toHeight];
        Parallel.For(0, toWidth, x =>
        {
            for (var y = 0; y < toHeight; y++)
            {
                double from = y * scaleY, to = (y + 1) * scaleY, sum = 0;
                for (var i = (int)from; i < Math.Min(height, (int)Math.Ceiling(to)); i++) sum += across[i * toWidth + x] * (Math.Min(to, i + 1) - Math.Max(from, i));
                result[y * toWidth + x] = (float)(sum / scaleY);
            }
        });
        return result;
    }

    /// <summary>Mitchell's cubic at distance <paramref name="t"/> past the pixel before (0..1), for the four pixels round it, by Skia's coefficients for B = C = 1/3.</summary>
    internal static void Weights(float t, Span<float> weights)
    {
        const float B = 1 / 3f, C = 1 / 3f;
        ReadOnlySpan<float> c0 = [B / 6, 1 - 2 * B / 6, B / 6, 0];
        ReadOnlySpan<float> c1 = [-3 * B / 6 - C, 0, 3 * B / 6 + C, 0];
        ReadOnlySpan<float> c2 = [3 * B / 6 + 2 * C, -3 + 12 * B / 6 + C, 3 - 15 * B / 6 - 2 * C, -C];
        ReadOnlySpan<float> c3 = [-B / 6 - C, 2 - 9 * B / 6 - C, -2 + 9 * B / 6 + C, B / 6 + C];
        for (var tap = 0; tap < 4; tap++) weights[tap] = ((c3[tap] * t + c2[tap]) * t + c1[tap]) * t + c0[tap];
    }

    /// <summary>For each of <paramref name="size"/> pixels, the four pixels of <paramref name="length"/> it is made of, the edge's repeated beyond it, and their weights.</summary>
    private static (int[] Pixels, float[] Weights) Taps(int length, int size)
    {
        var pixels = new int[size * 4];
        var weights = new float[size * 4];
        var scale = (float)((double)length / size);
        for (var at = 0; at < size; at++)
        {
            var centre = (at + 0.5f) * scale;
            var t = Fraction(centre + 0.5f);
            Weights(t, weights.AsSpan(at * 4, 4));
            for (var tap = 0; tap < 4; tap++) pixels[at * 4 + tap] = (int)Math.Clamp(MathF.Floor(centre - 1.5f + tap), 0, length - 1);
        }
        return (pixels, weights);
    }

    /// <summary>Each 8-bit value as 0..1, as Skia reads one: times 1/255.</summary>
    private static readonly float[] Unit = Enumerable.Range(0, 256).Select(value => value * (1 / 255f)).ToArray();

    /// <summary>
    /// Each colour of each alpha (at alpha × 256 + colour) as Skia holds it, from 0 to 1: premultiplied by the alpha to 8 bits,
    /// halves up, and divided back by it; 0 where the alpha is.
    /// </summary>
    private static readonly float[] Held = Enumerable.Range(0, 256 * 256).Select(at =>
    {
        int alpha = at / 256, colour = at % 256;
        if (alpha == 0) return 0f;
        var premultiplied = (int)(colour * alpha / 255f + 0.5f);
        return Unit[Math.Min(255, (int)(premultiplied * 255f / alpha + 0.5f))];
    }).ToArray();

    private static float Fraction(float value) => value - MathF.Floor(value);

    /// <summary>A value of 0..1 as 8 bits, halves rounded up.</summary>
    private static byte Byte(float value) => (byte)(int)(Math.Clamp(value, 0f, 1f) * 255 + 0.5f);
}
