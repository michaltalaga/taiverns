using System.Buffers.Binary;
using System.Text.Json.Nodes;
using Microsoft.ML.OnnxRuntime.Tensors;
using Taiverns.Client;

namespace Taiverns.Worker.Plugins.Onnx;

/// <summary>How a picture is brought to the network's size: its short side scaled, its shape kept, or stretched to a square.</summary>
internal enum EmbedResize { ShortSide, Square }

/// <summary>How a side is made a multiple of the patch: cut down to the multiple below, or padded up to the one above.</summary>
internal enum EmbedFit { Crop, Pad }

/// <summary>Which vector of the output is the picture's: the first token's, the mean of the tokens, or the output as it is, already pooled.</summary>
internal enum EmbedPooling { Cls, Mean, Pooled }

/// <summary>
/// How an embedding network takes a picture and what of its output is the embedding (CONTEXT.md, decision 56). A model
/// version's defaults may give each setting, and a todo's input any of them, for its picture, over them; what neither gives
/// is the plugin's own, or the network's.
/// <list type="bullet">
/// <item><see cref="Resize"/> and <see cref="Size"/>: the picture's short side scaled to the size, its shape kept, or the
/// picture stretched to a square of it; the network's side where it fixes a square, else 224.</item>
/// <item><see cref="Crop"/>: the square cut from the middle of the resized picture, as most models' processors do; the
/// network's own size where it fixes one. Without it, each side is made a multiple of <see cref="Patch"/> by
/// <see cref="Fit"/>.</item>
/// <item><see cref="Fill"/>: the colour behind the picture's transparent parts and of any padding, mid grey.</item>
/// <item><see cref="Mean"/>, <see cref="Deviation"/>: each channel's, red, green and blue, on a 0-to-1 scale, ImageNet's; and
/// the order the network takes the channels in, <see cref="Bgr"/>.</item>
/// <item><see cref="Output"/>, the network's output to read, its first; <see cref="Pooling"/>, which of its vectors, from its
/// shape when not given; <see cref="Skip"/>, the tokens the mean leaves out at the start, a class token and registers; and
/// <see cref="L2"/>, whether the vector is scaled to a length of 1.</item>
/// </list>
/// </summary>
internal sealed record EmbedSettings(EmbedResize Resize, int? Size, int? Crop, int Patch, EmbedFit Fit, double[] Fill, double[] Mean, double[] Deviation, bool Bgr, string? Output, EmbedPooling? Pooling, int Skip, bool L2)
{
    public const int DefaultSize = 224;

    public const string InputWhat = "the todo's input", DefaultsWhat = "the model's defaults";

    public static IReadOnlySet<string> Keys { get; } = new HashSet<string> { "resize", "size", "crop", "patch", "fit", "fill", "mean", "deviation", "channels", "output", "pooling", "skip", "l2" };

    /// <summary>A todo's settings: its input's over its model version's defaults, over the plugin's own.</summary>
    public static EmbedSettings Parse(JsonNode? input, JsonNode? defaults)
    {
        var given = Fields.Of(input, InputWhat, Keys);
        var model = Fields.Of(defaults, DefaultsWhat, Keys);
        T Either<T>(string key, Func<JsonObject, string, T> read) => given.ContainsKey(key) ? read(given, InputWhat) : read(model, DefaultsWhat);
        var fill = Either("fill", (fields, what) => Fields.Numbers(fields, "fill", what, 3, 0, 255)) ?? MatteSettings.MidGrey;
        if (fill.Any(channel => channel != Math.Floor(channel))) throw Fields.Invalid("fill must be three whole numbers, a colour's red, green and blue, each from 0 to 255.");
        return new(
            Either("resize", (fields, what) => Fields.Choice(fields, "resize", what, ("shortSide", EmbedResize.ShortSide), ("square", EmbedResize.Square))) ?? EmbedResize.ShortSide,
            Either("size", (fields, what) => Fields.Whole(fields, "size", what, 16, 4096)),
            Either("crop", (fields, what) => Fields.Whole(fields, "crop", what, 16, 4096)),
            Either("patch", (fields, what) => Fields.Whole(fields, "patch", what, 1, 64)) ?? 1,
            Either("fit", (fields, what) => Fields.Choice(fields, "fit", what, ("crop", EmbedFit.Crop), ("pad", EmbedFit.Pad))) ?? EmbedFit.Crop,
            fill,
            Either("mean", (fields, what) => Fields.Numbers(fields, "mean", what, 3, 0, 1)) ?? MatteSettings.ImageNetMean,
            Either("deviation", (fields, what) => Fields.Numbers(fields, "deviation", what, 3, 0.001, 1)) ?? MatteSettings.ImageNetDeviation,
            (Either("channels", (fields, what) => Fields.Choice(fields, "channels", what, ("rgb", false), ("bgr", true))) ?? false),
            Either("output", (fields, what) => Fields.Text(fields, "output", what)),
            Either("pooling", (fields, what) => Fields.Choice<EmbedPooling>(fields, "pooling", what, ("cls", EmbedPooling.Cls), ("mean", EmbedPooling.Mean), ("pooled", EmbedPooling.Pooled))),
            Either("skip", (fields, what) => Fields.Whole(fields, "skip", what, 0, 64)) ?? 0,
            Either("l2", (fields, what) => Fields.Flag(fields, "l2", what)) ?? false);
    }

    /// <summary>
    /// The settings as the todo's output document keeps them, each as it was used, to run it again: the size, the crop, the
    /// output and the pooling as worked out for the network, and the width and height of the picture it took.
    /// </summary>
    public JsonObject Parameters(int size, int? crop, string output, EmbedPooling pooling, int width, int height) => new()
    {
        ["resize"] = Resize == EmbedResize.Square ? "square" : "shortSide",
        ["size"] = size,
        ["crop"] = crop,
        ["patch"] = Patch,
        ["fit"] = Fit == EmbedFit.Pad ? "pad" : "crop",
        ["fill"] = new JsonArray([.. Fill.Select(value => (JsonNode)(int)value)]),
        ["mean"] = new JsonArray([.. Mean.Select(value => (JsonNode)value)]),
        ["deviation"] = new JsonArray([.. Deviation.Select(value => (JsonNode)value)]),
        ["channels"] = Bgr ? "bgr" : "rgb",
        ["output"] = output,
        ["pooling"] = pooling switch { EmbedPooling.Cls => "cls", EmbedPooling.Mean => "mean", _ => "pooled" },
        ["skip"] = Skip,
        ["l2"] = L2,
        ["width"] = width,
        ["height"] = height,
    };
}

/// <summary>
/// <c>image.embed</c>: a todo's picture as a vector of floats, by a vision network (CONTEXT.md, decision 56). The picture is
/// <list type="number">
/// <item>resized as PIL resizes (<see cref="Resampling.Resize"/>): its short side to the size, or to a square of it;</item>
/// <item>cut to the network's input: the crop from its middle, else each side made a multiple of the patch, cut or padded,
/// a side the network fixes to that side;</item>
/// <item>normalised, each channel less its mean over its deviation, and handed over as one batch of three planes, in the
/// order the network takes them;</item>
/// <item>and its embedding is one vector of the output: the output as it is, when it is already pooled (<c>[1, dim]</c>),
/// or of its tokens (<c>[1, tokens, dim]</c>) the first, the class token, or their mean; scaled to a length of 1 if asked.</item>
/// </list>
/// The output is <c>{ "dimensions", "embedding" }</c>: the vector's floats, each 4 bytes little-endian, in base64, which
/// keeps every bit of them in a third more than their bytes.
/// </summary>
internal sealed class Embedding : IOnnxTask
{
    public const string Stage = "embedding";

    public string Kind => OnnxPlugin.Embed;

    public IReadOnlySet<string> InputKeys => EmbedSettings.Keys;

    public TodoResult Run(OnnxModel model, Job job, Todo todo, IJobContext context)
    {
        var settings = EmbedSettings.Parse(todo.Input, job.Model?.Defaults);
        var input = InputOf(model);
        var output = OutputOf(model, settings);
        if (todo.Files.Count != 1) throw Fields.Invalid($"{Kind} embeds one picture, the todo's one file: it has {todo.Files.Count}. Post a todo for each picture.");
        context.Cancellation.ThrowIfCancellationRequested();
        context.Report(new Progress(Stage, 0, 1));

        var picture = ImageFiles.ReadRgba(todo.Files[0]);
        var frame = FrameOf(picture.Width, picture.Height, settings, input.Width, input.Height);
        var rgb = Resampling.Resize(picture, frame.Width, frame.Height, frame.Left, frame.Top, frame.ToWidth, frame.ToHeight, [.. settings.Fill.Select(channel => (byte)channel)]);
        var planes = Planes(rgb, frame.ToWidth, frame.ToHeight, settings);
        var outputs = model.Run(input.Name, planes, [1, 3, frame.ToHeight, frame.ToWidth], [output], todo.Number == job.Todos[^1].Number, context.Cancellation);
        var (vector, pooling) = Pool(outputs.Single(), settings);
        if (settings.L2) ToUnitLength(vector);

        context.Report(new Progress(Stage, 1, 1));
        return new TodoResult(new JsonObject { ["dimensions"] = vector.Length, ["embedding"] = Encode(vector) }, [], Parameters: settings.Parameters(frame.Size, frame.Crop, output, pooling, frame.ToWidth, frame.ToHeight));
    }

    /// <summary>The network's input, and the sides its shape fixes, null for a side it leaves open. A network that takes no picture of three channels isn't one for this kind.</summary>
    internal (string Name, int? Width, int? Height) InputOf(OnnxModel model)
    {
        if (model.Inputs is not [{ Type: TensorElementType.Float, Shape: [_, var channels, var height, var width] } input] || channels is not (3 or -1))
            throw new PluginException($"The model isn't a network {Kind} runs: it must take one picture, as floats shaped [1, 3, height, width].", "unknownModel");
        return (input.Name, width > 0 ? (int)width : null, height > 0 ? (int)height : null);
    }

    /// <summary>The output the settings name, else the network's first; one the network doesn't have, or not of floats, is invalid input.</summary>
    internal static string OutputOf(OnnxModel model, EmbedSettings settings)
    {
        var name = settings.Output ?? model.Outputs[0].Name;
        if (model.Outputs.FirstOrDefault(output => output.Name == name) is not { } found) throw Fields.Invalid($"The network has no output {name}: its outputs are {string.Join(", ", model.Outputs.Select(output => output.Name))}.");
        if (found.Type != TensorElementType.Float) throw Fields.Invalid($"The network's output {name} isn't of floats: choose another with output.");
        return name;
    }

    /// <summary>
    /// The picture's resized size, the window cut from it for the network, and where: <see cref="Frame.Size"/> and
    /// <see cref="Frame.Crop"/> as used. A window larger than the resized picture is padded with the fill, centred; one
    /// smaller is cut from its middle, the smaller half of what is left out before it.
    /// </summary>
    internal sealed record Frame(int Size, int? Crop, int Width, int Height, int Left, int Top, int ToWidth, int ToHeight);

    internal static Frame FrameOf(int width, int height, EmbedSettings settings, int? networkWidth, int? networkHeight)
    {
        var fixedSide = networkWidth is { } w && networkHeight is { } h ? Math.Min(w, h) : networkWidth ?? networkHeight;
        var size = settings.Size ?? fixedSide ?? EmbedSettings.DefaultSize;
        if (settings.Crop is { } asked && ((networkWidth is { } fixedWidth && fixedWidth != asked) || (networkHeight is { } fixedHeight && fixedHeight != asked)))
            throw Fields.Invalid($"crop is {asked}, but the network takes {networkWidth?.ToString() ?? "any width"} by {networkHeight?.ToString() ?? "any height"}.");
        var crop = settings.Crop ?? (networkWidth == networkHeight ? networkWidth : null);
        var (resizedWidth, resizedHeight) = settings.Resize == EmbedResize.Square ? (size, size)
            : width <= height ? (size, (int)((long)height * size / width)) : ((int)((long)width * size / height), size);
        int Side(int resized, int? network) => network ?? crop ?? (settings.Fit == EmbedFit.Crop ? Math.Max(settings.Patch, resized / settings.Patch * settings.Patch) : (resized + settings.Patch - 1) / settings.Patch * settings.Patch);
        var (toWidth, toHeight) = (Side(resizedWidth, networkWidth), Side(resizedHeight, networkHeight));
        return new(size, crop, resizedWidth, resizedHeight, (resizedWidth - toWidth) / 2, (resizedHeight - toHeight) / 2, toWidth, toHeight);
    }

    /// <summary>The window as the network takes it: three planes, in its order of channels, each value less its channel's mean over its deviation.</summary>
    internal static float[] Planes(byte[] rgb, int width, int height, EmbedSettings settings) => Planes(rgb, width, height, settings.Mean, settings.Deviation, settings.Bgr);

    /// <summary>A picture of RGB as a network takes it: three planes, in its order of channels (<paramref name="bgr"/> for blue first), each value on a 0-to-1 scale less its channel's mean over its deviation.</summary>
    internal static float[] Planes(byte[] rgb, int width, int height, double[] means, double[] deviations, bool bgr)
    {
        var pixels = width * height;
        var planes = new float[3 * pixels];
        for (var plane = 0; plane < 3; plane++)
        {
            var channel = bgr ? 2 - plane : plane;
            float mean = (float)means[channel], deviation = (float)deviations[channel];
            for (var pixel = 0; pixel < pixels; pixel++) planes[plane * pixels + pixel] = (rgb[pixel * 3 + channel] / 255f - mean) / deviation;
        }
        return planes;
    }

    /// <summary>
    /// The picture's vector in the output: the output itself when it is one vector, all its sizes but one 1; else of its
    /// tokens, <c>[1, tokens, dim]</c>, the first or their mean, past the tokens <see cref="EmbedSettings.Skip"/> leaves out.
    /// </summary>
    internal static (float[] Vector, EmbedPooling Pooling) Pool(Output output, EmbedSettings settings)
    {
        var shape = output.Shape;
        var shown = $"{output.Name}, shaped [{string.Join(", ", shape)}]";
        if (shape.Count(size => size != 1) <= 1 && output.Values.Length > 0)
        {
            if (settings.Pooling is EmbedPooling.Cls or EmbedPooling.Mean) throw Fields.Invalid($"The output {shown}, is one vector, already pooled: leave pooling out, or set it to pooled.");
            return (output.Values, EmbedPooling.Pooled);
        }
        if (shape is not [1, var tokens, var dimensions]) throw Fields.Invalid($"The output {shown}, isn't an embedding: {OnnxPlugin.Embed} reads one vector ([1, dim]) or tokens ([1, tokens, dim]). Choose another with output.");
        var pooling = settings.Pooling ?? EmbedPooling.Cls;
        if (pooling == EmbedPooling.Pooled) throw Fields.Invalid($"The output {shown}, has {tokens} tokens, not one vector: set pooling to cls or mean, or choose another output.");
        var dim = (int)dimensions;
        if (pooling == EmbedPooling.Cls) return (output.Values[..dim], pooling);
        if (settings.Skip >= tokens) throw Fields.Invalid($"skip is {settings.Skip}, but the output {shown}, has only {tokens} tokens.");
        var sums = new double[dim];
        for (var token = settings.Skip; token < tokens; token++)
            for (var at = 0; at < dim; at++) sums[at] += output.Values[token * dim + at];
        var count = tokens - settings.Skip;
        return ([.. sums.Select(sum => (float)(sum / count))], pooling);
    }

    /// <summary>Scales the vector to a length of 1; a vector of zeros stays as it is.</summary>
    internal static void ToUnitLength(float[] vector)
    {
        var length = Math.Sqrt(vector.Sum(value => (double)value * value));
        if (length == 0) return;
        for (var at = 0; at < vector.Length; at++) vector[at] = (float)(vector[at] / length);
    }

    /// <summary>The vector's floats, each 4 bytes little-endian (IEEE 754's single), in base64.</summary>
    internal static string Encode(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        for (var at = 0; at < vector.Length; at++) BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(at * sizeof(float)), vector[at]);
        return Convert.ToBase64String(bytes);
    }

    /// <summary>The vector an output's <c>embedding</c> holds: the reverse of <see cref="Encode"/>, as a quest giver reads it.</summary>
    internal static float[] Decode(string embedding)
    {
        var bytes = Convert.FromBase64String(embedding);
        var vector = new float[bytes.Length / sizeof(float)];
        for (var at = 0; at < vector.Length; at++) vector[at] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(at * sizeof(float)));
        return vector;
    }
}
