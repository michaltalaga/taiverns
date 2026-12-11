using System.Text.Json.Nodes;
using Microsoft.ML.OnnxRuntime.Tensors;
using Taiverns.Client;

namespace Taiverns.Worker.Plugins.Onnx;

/// <summary>
/// How a matting network takes a picture: the mean and the deviation each channel is normalised by, on a 0-to-1 scale; the
/// colour a picture's transparent parts are laid over (<see cref="Fill"/>, 0 to 255 a channel); and the side of the square
/// it takes, for a network whose input leaves it open. A model version's defaults may give them all, and a todo's input the
/// first three, for its pictures; what neither gives is ImageNet's mean and deviation, mid grey, and 1024.
/// </summary>
internal sealed record MatteSettings(double[] Mean, double[] Deviation, double[] Fill, int? Size)
{
    public const int DefaultSize = 1024;

    public const string InputWhat = "the todo's input", DefaultsWhat = "the model's defaults";

    public static IReadOnlySet<string> InputKeys { get; } = new HashSet<string> { "mean", "deviation", "fill" };

    public static IReadOnlySet<string> DefaultKeys { get; } = new HashSet<string>(InputKeys) { "size" };

    public static double[] ImageNetMean { get; } = [0.485, 0.456, 0.406];

    public static double[] ImageNetDeviation { get; } = [0.229, 0.224, 0.225];

    public static double[] MidGrey { get; } = [128, 128, 128];

    /// <summary>A todo's settings: its input's over its model version's defaults, over the plugin's own.</summary>
    public static MatteSettings Parse(JsonNode? input, JsonNode? defaults)
    {
        var given = Fields.Of(input, InputWhat, InputKeys);
        var model = Fields.Of(defaults, DefaultsWhat, DefaultKeys);
        double[]? Either(string key, double min, double max) => given.ContainsKey(key) ? Fields.Numbers(given, key, InputWhat, 3, min, max) : Fields.Numbers(model, key, DefaultsWhat, 3, min, max);
        var fill = Either("fill", 0, 255) ?? MidGrey;
        if (fill.Any(channel => channel != Math.Floor(channel))) throw Fields.Invalid("fill must be three whole numbers, a colour's red, green and blue, each from 0 to 255.");
        return new(Either("mean", 0, 1) ?? ImageNetMean, Either("deviation", 0.001, 1) ?? ImageNetDeviation, fill, Fields.Whole(model, "size", DefaultsWhat, 32, 4096));
    }

    /// <summary>The settings as the todo's output document keeps them, the size the network took among them, to run it again.</summary>
    public JsonObject Parameters(int size) => new()
    {
        ["mean"] = new JsonArray([.. Mean.Select(value => (JsonNode)value)]),
        ["deviation"] = new JsonArray([.. Deviation.Select(value => (JsonNode)value)]),
        ["fill"] = new JsonArray([.. Fill.Select(value => (JsonNode)(int)value)]),
        ["size"] = size,
    };
}

/// <summary>
/// <c>image.matte</c>: how much of each pixel of each of a todo's pictures belongs to its subject, from 0 to 1, by a matting
/// network that takes a square picture and gives a matte of the same square (CONTEXT.md, decision 52). Each picture is
/// <list type="number">
/// <item>stretched to the network's square over the fill, with Mitchell's cubic filter (<see cref="Resampling.Stretch"/>);</item>
/// <item>normalised, each channel less its mean over its deviation, and handed over as one batch of three planes;</item>
/// <item>its matte is the network's last output of one plane of that square, through a sigmoid when its values aren't
/// already from 0 to 1;</item>
/// <item>and shrunk back to the picture's size, each pixel the average of the area it covers (<see cref="Resampling.ByArea"/>).</item>
/// </list>
/// A todo's loot is one matte per picture, in the todo's order, each a grey PNG of the picture's size, 0 to 255 for 0 to 1.
/// </summary>
internal sealed class Matting : IOnnxTask
{
    public const string Stage = "matting";

    public string Kind => OnnxPlugin.Matte;

    public IReadOnlySet<string> InputKeys => MatteSettings.InputKeys;

    public TodoResult Run(OnnxModel model, Job job, Todo todo, IJobContext context)
    {
        var settings = MatteSettings.Parse(todo.Input, job.Model?.Defaults);
        var (input, size) = InputOf(model, settings);
        if (todo.Files.Count == 0) throw Fields.Invalid($"{Kind} needs pictures to matte, as the todo's files.");

        var mattes = new JsonArray();
        var files = new List<FileInfo>();
        var fill = settings.Fill.Select(channel => (byte)channel).ToArray();
        for (var index = 0; index < todo.Files.Count; index++)
        {
            context.Cancellation.ThrowIfCancellationRequested();
            context.Report(new Progress(Stage, index, todo.Files.Count));
            var file = todo.Files[index];
            var picture = ImageFiles.ReadRgba(file);
            var last = todo.Number == job.Todos[^1].Number && index == todo.Files.Count - 1;
            var values = Matte(model, input, size, Normalised(Resampling.Stretch(picture, size, fill), size, settings), last, context.Cancellation);
            var matte = Resampling.ByArea(values, size, size, picture.Width, picture.Height);
            var png = new FileInfo(Path.Combine(context.WorkDirectory.FullName, $"matte-{index + 1}.png"));
            File.WriteAllBytes(png.FullName, ImageFiles.Png(new Picture(picture.Width, picture.Height, 1, Bytes(matte)), []));
            files.Add(png);
            mattes.Add(new JsonObject { ["picture"] = file.Name, ["width"] = picture.Width, ["height"] = picture.Height });
        }
        context.Report(new Progress(Stage, todo.Files.Count, todo.Files.Count));
        return new TodoResult(new JsonObject { ["mattes"] = mattes }, files, Parameters: settings.Parameters(size));
    }

    /// <summary>
    /// The network's input, and the side of its square: the size its shape fixes, else the model's defaults' size, else
    /// <see cref="MatteSettings.DefaultSize"/>. A network that takes no square picture of three channels isn't one for this kind.
    /// </summary>
    internal (string Name, int Size) InputOf(OnnxModel model, MatteSettings settings)
    {
        if (model.Inputs is not [{ Type: TensorElementType.Float, Shape: [_, var channels, var height, var width] } input] || channels is not (3 or -1))
            throw new PluginException($"The model isn't a network {Kind} runs: it must take one picture, as floats shaped [1, 3, size, size].", "unknownModel");
        if (height > 0 && width > 0 && height != width) throw new PluginException($"The model takes a picture of {width} by {height}: {Kind} runs networks that take a square.", "unknownModel");
        var fixedSize = height > 0 ? height : width > 0 ? width : (long?)null;
        if (fixedSize is { } size)
        {
            if (settings.Size is { } asked && asked != size) throw Fields.Invalid($"The model's defaults give a size of {asked}, but the network takes {size} by {size}.");
            return (input.Name, (int)size);
        }
        return (input.Name, settings.Size ?? MatteSettings.DefaultSize);
    }

    /// <summary>The stretched picture as the network takes it: three planes, red, green and blue, each value less its channel's mean over its deviation.</summary>
    internal static float[] Normalised(byte[] rgb, int size, MatteSettings settings)
    {
        var planes = new float[3 * size * size];
        var pixels = size * size;
        for (var channel = 0; channel < 3; channel++)
        {
            float mean = (float)settings.Mean[channel], deviation = (float)settings.Deviation[channel];
            for (var pixel = 0; pixel < pixels; pixel++) planes[channel * pixels + pixel] = (rgb[pixel * 3 + channel] / 255f - mean) / deviation;
        }
        return planes;
    }

    /// <summary>The network's matte of one picture: its last output of one plane of the square, from 0 to 1.</summary>
    private float[] Matte(OnnxModel model, string input, int size, float[] planes, bool last, CancellationToken cancellation)
    {
        var outputs = model.Run(input, planes, [1, 3, size, size], null, last, cancellation);
        var matte = outputs.LastOrDefault(output => output.Shape is [1, 1, var height, var width] && height == size && width == size)
            ?? throw new PluginException($"The model gives no matte: {Kind} takes the network's last output shaped [1, 1, {size}, {size}], and it gives {string.Join(", ", outputs.Select(output => $"[{string.Join(", ", output.Shape)}]"))}.", "unknownModel");
        return Probabilities(matte.Values);
    }

    /// <summary>
    /// The values as probabilities: as they are when they are already from 0 to 1, within a little; otherwise they are the
    /// network's logits, and go through a sigmoid.
    /// </summary>
    internal static float[] Probabilities(float[] values)
    {
        float min = float.MaxValue, max = float.MinValue;
        foreach (var value in values) (min, max) = (Math.Min(min, value), Math.Max(max, value));
        if (min >= -0.01f && max <= 1.01f) return values;
        for (var index = 0; index < values.Length; index++) values[index] = 1f / (1f + MathF.Exp(-values[index]));
        return values;
    }

    /// <summary>A matte as 8 bits a pixel, 0 to 255 for 0 to 1, rounded to the nearest, halves to even.</summary>
    internal static byte[] Bytes(float[] matte) => matte.Select(value => (byte)Math.Clamp(MathF.Round(value * 255), 0, 255)).ToArray();
}
