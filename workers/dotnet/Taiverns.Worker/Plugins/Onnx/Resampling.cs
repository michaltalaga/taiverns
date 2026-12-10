namespace Taiverns.Worker.Plugins.Onnx;

/// <summary>
/// Pictures resized to a network's input, and what comes out shrunk back to the picture's size, each step done as the
/// tools a network is commonly run with do it: for a matting network, as Skia draws (CONTEXT.md, decision 52); for an
/// embedding network, as PIL resizes, which the models' own image processors use (decision 56); for a detection network,
/// as OpenCV resizes, which their own code uses (decision 57).
/// </summary>
internal static class Resampling
{
    /// <summary>
    /// The picture, of 4 channels (RGBA), resized to <paramref name="width"/> by <paramref name="height"/> as PIL resizes with
    /// its bicubic filter (a = -0.5), and the window of <paramref name="toWidth"/> by <paramref name="toHeight"/> at
    /// (<paramref name="left"/>, <paramref name="top"/>) of it cut out, as RGB over <paramref name="fill"/>:
    /// <list type="bullet">
    /// <item>shrinking, the filter widens by the scale, so that each pixel weighs all the picture it covers, not 4 by 4 of
    /// it, and nothing aliases; taps past the picture's edge are left out, and the rest weighed up to 1;</item>
    /// <item>across first, then down, in floats, the colours premultiplied by their alpha, as PIL resizes a picture with
    /// transparency;</item>
    /// <item>each pixel then laid over the fill by its alpha, and rounded to 8 bits, halves up; where the window reaches past
    /// the resized picture, a pixel is the fill.</item>
    /// </list>
    /// Only the window is worked out, so that a long side made much longer is not resized whole.
    /// </summary>
    public static byte[] Resize(Picture picture, int width, int height, int left, int top, int toWidth, int toHeight, byte[] fill)
    {
        if (picture.Channels != 4) throw new ArgumentException("The picture must be RGBA.", nameof(picture));
        var pixels = picture.Pixels;
        var (columns, rows) = (Coefficients(picture.Width, width, left, toWidth), Coefficients(picture.Height, height, top, toHeight));
        // Across: each of the picture's rows the window's rows reach, as premultiplied RGBA at the window's columns.
        var across = new float[picture.Height * toWidth * 4];
        var needed = new bool[picture.Height];
        foreach (var row in rows) if (row is { } taps) for (var tap = 0; tap < taps.Weights.Length; tap++) needed[taps.First + tap] = true;
        Parallel.For(0, picture.Height, y =>
        {
            if (!needed[y]) return;
            for (var x = 0; x < toWidth; x++)
            {
                if (columns[x] is not { } taps) continue;
                float red = 0, green = 0, blue = 0, alpha = 0;
                for (var tap = 0; tap < taps.Weights.Length; tap++)
                {
                    var at = (y * picture.Width + taps.First + tap) * 4;
                    var weight = taps.Weights[tap];
                    var shown = pixels[at + 3] * (1 / 255f);
                    red += weight * pixels[at] * shown;
                    green += weight * pixels[at + 1] * shown;
                    blue += weight * pixels[at + 2] * shown;
                    alpha += weight * shown;
                }
                var to = (y * toWidth + x) * 4;
                (across[to], across[to + 1], across[to + 2], across[to + 3]) = (red, green, blue, alpha);
            }
        });
        // Down: each of the window's pixels, laid over the fill.
        var window = new byte[toWidth * toHeight * 3];
        Parallel.For(0, toHeight, y =>
        {
            for (var x = 0; x < toWidth; x++)
            {
                var to = (y * toWidth + x) * 3;
                if (rows[y] is not { } taps || columns[x] is null)
                {
                    (window[to], window[to + 1], window[to + 2]) = (fill[0], fill[1], fill[2]);
                    continue;
                }
                float red = 0, green = 0, blue = 0, alpha = 0;
                for (var tap = 0; tap < taps.Weights.Length; tap++)
                {
                    var at = ((taps.First + tap) * toWidth + x) * 4;
                    var weight = taps.Weights[tap];
                    red += weight * across[at];
                    green += weight * across[at + 1];
                    blue += weight * across[at + 2];
                    alpha += weight * across[at + 3];
                }
                var behind = 1 - Math.Clamp(alpha, 0f, 1f);
                window[to] = Rounded(red + fill[0] * behind);
                window[to + 1] = Rounded(green + fill[1] * behind);
                window[to + 2] = Rounded(blue + fill[2] * behind);
            }
        });
        return window;
    }

    /// <summary>PIL's bicubic filter, a = -0.5, which reaches 2 pixels each way.</summary>
    internal static double Bicubic(double x)
    {
        const double A = -0.5;
        x = Math.Abs(x);
        return x < 1 ? ((A + 2) * x - (A + 3)) * x * x + 1 : x < 2 ? (((x - 5) * x + 8) * x - 4) * A : 0;
    }

    /// <summary>The taps of one pixel of a resize: the first of the source's pixels it weighs, and their weights, which add up to 1.</summary>
    internal sealed record Kernel(int First, float[] Weights);

    /// <summary>
    /// For each of the window's <paramref name="count"/> pixels from <paramref name="start"/> of a side resized from
    /// <paramref name="length"/> to <paramref name="size"/>, its taps, as PIL works them out; null for a pixel past the
    /// resized side, which is the fill's.
    /// </summary>
    internal static Kernel?[] Coefficients(int length, int size, int start, int count)
    {
        var taps = new Kernel?[count];
        var scale = (double)length / size;
        var widened = Math.Max(scale, 1);
        var support = 2 * widened;
        for (var at = 0; at < count; at++)
        {
            var pixel = start + at;
            if (pixel < 0 || pixel >= size) continue;
            var centre = (pixel + 0.5) * scale;
            int first = Math.Max(0, (int)(centre - support + 0.5)), last = Math.Min(length, (int)(centre + support + 0.5));
            var weights = new double[last - first];
            for (var tap = 0; tap < weights.Length; tap++) weights[tap] = Bicubic((first + tap - centre + 0.5) / widened);
            var sum = weights.Sum();
            taps[at] = new Kernel(first, [.. weights.Select(weight => (float)(sum == 0 ? 0 : weight / sum))]);
        }
        return taps;
    }

    private static byte Rounded(float value) => (byte)(int)(Math.Clamp(value, 0f, 255f) + 0.5f);

    /// <summary>
    /// The picture, of 4 channels (RGBA), resized to <paramref name="width"/> by <paramref name="height"/> as OpenCV resizes
    /// with its bilinear filter (<c>INTER_LINEAR</c>), which detection networks' own code resizes with, and the window of
    /// <paramref name="toWidth"/> by <paramref name="toHeight"/> at (<paramref name="left"/>, <paramref name="top"/>) of it
    /// cut out, as RGB over <paramref name="fill"/>:
    /// <list type="bullet">
    /// <item>each pixel's centre is mapped back onto the picture, and the 2 by 2 pixels round it weighed by how near it is to
    /// each, the picture's edge repeated beyond it. Shrinking doesn't widen the filter, as OpenCV's doesn't;</item>
    /// <item>the colours are premultiplied by their alpha, so that a clear pixel's colour doesn't show, and each pixel laid
    /// over the fill by its alpha;</item>
    /// <item>and rounded to 8 bits, halves up; where the window reaches past the resized picture, a pixel is the fill.</item>
    /// </list>
    /// OpenCV works in fixed point, so a pixel may differ from its by a level.
    /// </summary>
    public static byte[] Linear(Picture picture, int width, int height, int left, int top, int toWidth, int toHeight, byte[] fill)
    {
        if (picture.Channels != 4) throw new ArgumentException("The picture must be RGBA.", nameof(picture));
        var pixels = picture.Pixels;
        var (columns, rows) = (Pairs(picture.Width, width, left, toWidth), Pairs(picture.Height, height, top, toHeight));
        var window = new byte[toWidth * toHeight * 3];
        Parallel.For(0, toHeight, y =>
        {
            for (var x = 0; x < toWidth; x++)
            {
                var to = (y * toWidth + x) * 3;
                if (rows[y] is not { } row || columns[x] is not { } column)
                {
                    (window[to], window[to + 1], window[to + 2]) = (fill[0], fill[1], fill[2]);
                    continue;
                }
                float red = 0, green = 0, blue = 0, alpha = 0;
                for (var j = 0; j < 2; j++)
                for (var i = 0; i < 2; i++)
                {
                    var weight = (j == 0 ? 1 - row.Far : row.Far) * (i == 0 ? 1 - column.Far : column.Far);
                    var at = ((j == 0 ? row.Near : row.Next) * picture.Width + (i == 0 ? column.Near : column.Next)) * 4;
                    var shown = weight * pixels[at + 3] * (1 / 255f);
                    red += shown * pixels[at];
                    green += shown * pixels[at + 1];
                    blue += shown * pixels[at + 2];
                    alpha += shown;
                }
                var behind = 1 - Math.Clamp(alpha, 0f, 1f);
                window[to] = Rounded(red + fill[0] * behind);
                window[to + 1] = Rounded(green + fill[1] * behind);
                window[to + 2] = Rounded(blue + fill[2] * behind);
            }
        });
        return window;
    }

    /// <summary>The two pixels of the source a pixel of a bilinear resize weighs, the second by <see cref="Far"/> and the first by the rest.</summary>
    internal sealed record Pair(int Near, int Next, float Far);

    /// <summary>
    /// For each of the window's <paramref name="count"/> pixels from <paramref name="start"/> of a side resized from
    /// <paramref name="length"/> to <paramref name="size"/>, its two pixels, as OpenCV works them out: the centre mapped back,
    /// <c>(x + 0.5) × length / size − 0.5</c>, and clamped to the side; null for a pixel past the resized side, which is the fill's.
    /// </summary>
    internal static Pair?[] Pairs(int length, int size, int start, int count)
    {
        var pairs = new Pair?[count];
        var scale = (double)length / size;
        for (var at = 0; at < count; at++)
        {
            var pixel = start + at;
            if (pixel < 0 || pixel >= size) continue;
            var centre = (float)((pixel + 0.5) * scale - 0.5);
            var near = (int)MathF.Floor(centre);
            var far = centre - near;
            if (near < 0) (near, far) = (0, 0);
            if (near >= length - 1) (near, far) = (length - 1, 0);
            pairs[at] = new Pair(near, Math.Min(near + 1, length - 1), far);
        }
        return pairs;
    }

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
