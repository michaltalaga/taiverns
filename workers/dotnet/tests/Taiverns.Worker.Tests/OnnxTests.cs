using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using StbImageSharp;
using Taiverns.Client;
using Taiverns.Worker.Engines;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.Onnx;

namespace Taiverns.Worker.Tests;

/// <summary>
/// Networks small enough to write by hand, in ONNX's own protobuf, for the plugin to load and run on the CPU build of ONNX
/// Runtime the tests carry. Each takes floats shaped [1, channels, height, width], a side of null left open.
/// </summary>
internal static class TinyNetworks
{
    /// <summary>A network whose outputs, in order, are each of <paramref name="reductions"/> across the channels ("ReduceMean", "ReduceMax"), each one plane.</summary>
    public static byte[] Reducing(long? size, params string[] reductions) => Model(
        [.. reductions.Select((reduction, index) => Node(reduction, "picture", $"plane{index}", Ints("axes", 1)))],
        Value("picture", 1, 3, size, size),
        [.. reductions.Select((_, index) => Value($"plane{index}", 1, 1, size, size))]);

    /// <summary>A network that hands its input back as it is, shaped <paramref name="shape"/>.</summary>
    public static byte[] Passing(params long?[] shape) => Model([Node("Identity", "picture", "same")], Value("picture", shape), [Value("same", shape)]);

    /// <summary>
    /// A network whose one output is the mean across the channels of the picture, each channel times its weight: the weights
    /// in the network's file, or, given <paramref name="location"/>, in a file of their own (<c>Data</c>) that the network
    /// finds beside it by that name, as ONNX keeps the weights of a network too big for one file.
    /// </summary>
    public static (byte[] Network, byte[]? Data) Weighing(long size, float[] weights, string? location = null)
    {
        var raw = new byte[weights.Length * sizeof(float)];
        for (var index = 0; index < weights.Length; index++) BitConverter.TryWriteBytes(raw.AsSpan(index * sizeof(float)), weights[index]);
        // TensorProto: dims 1, data_type 2 (1 for floats), name 8, raw_data 9, external_data 13 (each a key 1 and value 2), data_location 14 (1 for external).
        var tensor = new Proto().Varint(1, 1).Varint(1, weights.Length).Varint(1, 1).Varint(1, 1).Varint(2, 1).Text(8, "weights");
        if (location is null) tensor.Raw(9, raw);
        else tensor.Message(13, new Proto().Text(1, "location").Text(2, location)).Message(13, new Proto().Text(1, "length").Text(2, raw.Length.ToString(System.Globalization.CultureInfo.InvariantCulture))).Varint(14, 1);
        var network = Model([Node("Mul", ["picture", "weights"], "weighed"), Node("ReduceMean", "weighed", "plane0", Ints("axes", 1))], Value("picture", 1, weights.Length, size, size), [Value("plane0", 1, 1, size, size)], [tensor]);
        return (network, location is null ? null : raw);
    }

    /// <summary>
    /// A network that sees a picture as a vision transformer's tokens: its outputs are <c>tokens</c>, each pixel of the picture
    /// one token of its three channels, shaped [1, height × width, 3], and <c>pooled</c>, the mean of the pixels, [1, 3]. Its
    /// input's sides are <paramref name="width"/> and <paramref name="height"/>, null for a side left open.
    /// </summary>
    public static byte[] Tokens(long? width = null, long? height = null) => Model(
        [Node("Reshape", ["picture", "flat"], "columns"), Node("Transpose", ["columns"], "tokens", Ints("perm", 0, 2, 1)), Node("ReduceMean", ["picture"], "pooled", Ints("axes", 2, 3), Int("keepdims", 0))],
        Value("picture", 1, 3, height, width),
        [Value("tokens", 1, null, 3), Value("pooled", 1, 3)],
        [Longs("flat", 1, 3, -1)]);

    /// <summary>
    /// A detection network of the anchor-free layout, which sees each pixel of its square input of <paramref name="side"/> as
    /// an anchor: its one output, <c>output0</c>, shaped [1, 4 + 3 + keypoints × 3, side × side], gives each pixel a box of
    /// <paramref name="box"/> by <paramref name="box"/> round its centre, its red, green and blue as its scores for three
    /// classes, and <paramref name="keypoints"/> keypoints, the k-th k + 1 pixels right of its centre, each of a score of 0.5.
    /// </summary>
    public static byte[] Spots(int side, float box, int keypoints = 0)
    {
        var anchors = side * side;
        var boxes = new float[4 * anchors];
        var points = new float[3 * keypoints * anchors];
        for (var anchor = 0; anchor < anchors; anchor++)
        {
            float x = anchor % side + 0.5f, y = anchor / side + 0.5f;
            (boxes[anchor], boxes[anchors + anchor], boxes[2 * anchors + anchor], boxes[3 * anchors + anchor]) = (x, y, box, box);
            for (var point = 0; point < keypoints; point++)
                (points[3 * point * anchors + anchor], points[(3 * point + 1) * anchors + anchor], points[(3 * point + 2) * anchors + anchor]) = (x + point + 1, y, 0.5f);
        }
        var initializers = new List<Proto> { Longs("flat", 1, 3, -1), Floats("boxes", [1, 4, anchors], boxes) };
        if (keypoints > 0) initializers.Add(Floats("points", [1, 3 * keypoints, anchors], points));
        string[] parts = keypoints > 0 ? ["boxes", "scores", "points"] : ["boxes", "scores"];
        return Model(
            [Node("Reshape", ["picture", "flat"], "scores"), Node("Concat", parts, "output0", Int("axis", 1))],
            Value("picture", 1, 3, side, side),
            [Value("output0", 1, 4 + 3 + 3 * keypoints, anchors)],
            [.. initializers]);
    }

    /// <summary>
    /// A detection network of the anchor-based layout, as face detectors give it, on a square input of <paramref name="side"/>:
    /// for each of <paramref name="strides"/>, the brightness of each place of its grid, the mean of the picture there, as
    /// the score of each of its <paramref name="anchors"/>; boxes a stride from each anchor on every side; and five keypoints,
    /// the k-th k quarters of a stride right of and below it. Its outputs come in the layout's order: every stride's scores,
    /// then their boxes, then their keypoints.
    /// </summary>
    public static byte[] Faces(int side, int[] strides, int anchors)
    {
        var nodes = new List<Proto> { Node("ReduceMean", ["picture"], "grey", Ints("axes", 1)) };
        var initializers = new List<Proto> { Longs("column", -1, 1) };
        var outputs = new List<Proto>[] { [], [], [] };
        foreach (var stride in strides)
        {
            var rows = (side / stride) * (side / stride) * anchors;
            nodes.Add(Node("AveragePool", ["grey"], $"pooled{stride}", Ints("kernel_shape", stride, stride), Ints("strides", stride, stride)));
            nodes.Add(Node("Reshape", [$"pooled{stride}", "column"], anchors == 1 ? $"scores{stride}" : $"places{stride}"));
            if (anchors > 1)
            {
                nodes.Add(Node("Concat", [.. Enumerable.Repeat($"places{stride}", anchors)], $"beside{stride}", Int("axis", 1)));
                nodes.Add(Node("Reshape", [$"beside{stride}", "column"], $"scores{stride}"));
            }
            initializers.Add(Floats($"sides{stride}", [rows, 4], [.. Enumerable.Repeat(1f, rows * 4)]));
            initializers.Add(Floats($"offsets{stride}", [rows, 10], [.. Enumerable.Range(0, rows * 10).Select(at => at % 10 / 2 * 0.25f)]));
            nodes.Add(Node("Identity", [$"sides{stride}"], $"boxes{stride}"));
            nodes.Add(Node("Identity", [$"offsets{stride}"], $"points{stride}"));
            outputs[0].Add(Value($"scores{stride}", rows, 1));
            outputs[1].Add(Value($"boxes{stride}", rows, 4));
            outputs[2].Add(Value($"points{stride}", rows, 10));
        }
        return Model([.. nodes], Value("picture", 1, 3, side, side), [.. outputs.SelectMany(output => output)], [.. initializers]);
    }

    /// <summary>
    /// A detection network of the anchor-free layout whose input leaves its sides open: one anchor, whose box is
    /// (<paramref name="x"/>, <paramref name="y"/>) to (<paramref name="right"/>, <paramref name="bottom"/>) of the input,
    /// and whose scores for three classes are the picture's mean red, green and blue.
    /// </summary>
    public static byte[] Whole(float x, float y, float right, float bottom) => Model(
        [Node("ReduceMean", ["picture"], "means", Ints("axes", 2, 3)), Node("Reshape", ["means", "flat"], "scores"), Node("Concat", ["box", "scores"], "output0", Int("axis", 1))],
        Value("picture", 1, 3, null, null),
        [Value("output0", 1, 7, 1)],
        [Longs("flat", 1, 3, 1), Floats("box", [1, 4, 1], [(x + right) / 2, (y + bottom) / 2, right - x, bottom - y])]);

    // TensorProto of floats: dims 1, data_type 2 (1 for floats), name 8, raw_data 9.
    private static Proto Floats(string name, long[] dims, float[] values)
    {
        var raw = new byte[values.Length * sizeof(float)];
        for (var index = 0; index < values.Length; index++) BitConverter.TryWriteBytes(raw.AsSpan(index * sizeof(float)), values[index]);
        var tensor = new Proto();
        foreach (var dim in dims) tensor.Varint(1, dim);
        return tensor.Varint(2, 1).Text(8, name).Raw(9, raw);
    }

    // ModelProto: ir_version 1, opset_import 8 (an operator set's domain 1 and version 2), graph 7.
    private static byte[] Model(Proto[] nodes, Proto input, Proto[] outputs, Proto[]? initializers = null) => new Proto()
        .Varint(1, 8)
        .Message(8, new Proto().Text(1, "").Varint(2, 13))
        .Message(7, Graph(nodes, input, outputs, initializers ?? []))
        .ToArray();

    // GraphProto: node 1, name 2, initializer 5, input 11, output 12.
    private static Proto Graph(Proto[] nodes, Proto input, Proto[] outputs, Proto[] initializers)
    {
        var graph = new Proto();
        foreach (var node in nodes) graph.Message(1, node);
        graph.Text(2, "tiny");
        foreach (var initializer in initializers) graph.Message(5, initializer);
        graph.Message(11, input);
        foreach (var output in outputs) graph.Message(12, output);
        return graph;
    }

    // NodeProto: input 1, output 2, op_type 4, attribute 5.
    private static Proto Node(string operation, string input, string output, Proto? attribute = null) => Node(operation, [input], output, attribute is null ? [] : [attribute]);

    private static Proto Node(string operation, string[] inputs, string output, params Proto[] attributes)
    {
        var node = new Proto();
        foreach (var input in inputs) node.Text(1, input);
        node.Text(2, output).Text(4, operation);
        foreach (var attribute in attributes) node.Message(5, attribute);
        return node;
    }

    // AttributeProto: name 1, ints 8, type 20 (7 for ints).
    private static Proto Ints(string name, params long[] values)
    {
        var attribute = new Proto().Text(1, name);
        foreach (var value in values) attribute.Varint(8, value);
        return attribute.Varint(20, 7);
    }

    // AttributeProto: name 1, i 3, type 20 (2 for an int).
    private static Proto Int(string name, long value) => new Proto().Text(1, name).Varint(3, value).Varint(20, 2);

    // TensorProto of int64s: dims 1, data_type 2 (7 for int64), name 8, raw_data 9.
    private static Proto Longs(string name, params long[] values)
    {
        var raw = new byte[values.Length * sizeof(long)];
        for (var index = 0; index < values.Length; index++) BitConverter.TryWriteBytes(raw.AsSpan(index * sizeof(long)), values[index]);
        return new Proto().Varint(1, values.Length).Varint(2, 7).Text(8, name).Raw(9, raw);
    }

    // ValueInfoProto: name 1, type 2. TypeProto: tensor_type 1. Its elem_type 1 (1 for floats) and shape 2. A dimension: dim_value 1 or dim_param 2, each open one named by its place.
    private static Proto Value(string name, params long?[] shape)
    {
        var dimensions = new Proto();
        for (var at = 0; at < shape.Length; at++) dimensions.Message(1, shape[at] is { } value ? new Proto().Varint(1, value) : new Proto().Text(2, $"d{at}"));
        return new Proto().Text(1, name).Message(2, new Proto().Message(1, new Proto().Varint(1, 1).Message(2, dimensions)));
    }

    private sealed class Proto
    {
        private readonly MemoryStream bytes = new();

        public Proto Varint(int field, long value)
        {
            Number((ulong)field << 3);
            Number((ulong)value);
            return this;
        }

        public Proto Text(int field, string text) => Bytes(field, Encoding.UTF8.GetBytes(text));

        public Proto Message(int field, Proto message) => Bytes(field, message.ToArray());

        public Proto Raw(int field, byte[] value) => Bytes(field, value);

        public byte[] ToArray() => bytes.ToArray();

        private Proto Bytes(int field, byte[] value)
        {
            Number(((ulong)field << 3) | 2);
            Number((ulong)value.Length);
            bytes.Write(value);
            return this;
        }

        private void Number(ulong value)
        {
            do
            {
                var low = (byte)(value & 0x7F);
                value >>= 7;
                bytes.WriteByte(value == 0 ? low : (byte)(low | 0x80));
            }
            while (value != 0);
        }
    }
}

public sealed class MatteSettingsTests
{
    [Fact]
    public void Without_settings_a_picture_is_normalised_as_for_ImageNet_over_mid_grey()
    {
        var settings = MatteSettings.Parse(null, null);

        Assert.Equal(MatteSettings.ImageNetMean, settings.Mean);
        Assert.Equal(MatteSettings.ImageNetDeviation, settings.Deviation);
        Assert.Equal(MatteSettings.MidGrey, settings.Fill);
        Assert.Null(settings.Size);
    }

    [Fact]
    public void The_input_wins_over_the_models_defaults_which_fill_in_the_rest()
    {
        double[] modelMean = [0.5, 0.5, 0.5], modelDeviation = [0.25, 0.25, 0.25], ownMean = [0.4, 0.4, 0.4];
        var defaults = new JsonObject { ["mean"] = Numbers(modelMean), ["deviation"] = Numbers(modelDeviation), ["size"] = 512 };

        var settings = MatteSettings.Parse(new JsonObject { ["mean"] = Numbers(ownMean) }, defaults);

        Assert.Equal(ownMean, settings.Mean);
        Assert.Equal(modelDeviation, settings.Deviation);
        Assert.Equal(512, settings.Size);
    }

    [Fact]
    public void The_record_keeps_every_setting_and_the_size_the_network_took()
    {
        var settings = MatteSettings.Parse(null, null);

        var parameters = settings.Parameters(256);

        Assert.Equal(settings.Mean, parameters["mean"]!.AsArray().Select(value => value!.GetValue<double>()));
        Assert.Equal(settings.Deviation, parameters["deviation"]!.AsArray().Select(value => value!.GetValue<double>()));
        Assert.Equal(settings.Fill, parameters["fill"]!.AsArray().Select(value => (double)value!.GetValue<int>()));
        Assert.Equal(256, parameters["size"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("""{"mean":[0.5,0.5]}""", null)]
    [InlineData("""{"mean":[0.5,0.5,"a"]}""", null)]
    [InlineData("""{"mean":0.5}""", null)]
    [InlineData("""{"mean":[0.5,0.5,1.5]}""", null)]
    [InlineData("""{"deviation":[0.2,0,0.2]}""", null)]
    [InlineData("""{"fill":[128,128,300]}""", null)]
    [InlineData("""{"fill":[128,128,127.5]}""", null)]
    [InlineData("""{"size":512}""", null)]
    [InlineData("""{"colour":"red"}""", null)]
    [InlineData(null, """{"size":8}""")]
    [InlineData(null, """{"threshold":0.5}""")]
    [InlineData("""[0.5,0.5,0.5]""", null)]
    public void Settings_the_plugin_cant_read_fail_as_invalid_input(string? input, string? defaults)
    {
        var failure = Assert.Throws<PluginException>(() => MatteSettings.Parse(input is null ? null : JsonNode.Parse(input), defaults is null ? null : JsonNode.Parse(defaults)));

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
        Assert.False(failure.Retryable);
    }

    private static JsonArray Numbers(double[] values) => new([.. values.Select(value => (JsonNode)value)]);
}

public sealed class ResamplingTests
{
    [Theory]
    [InlineData(0f)]
    [InlineData(0.25f)]
    [InlineData(0.5f)]
    [InlineData(0.9f)]
    public void The_cubics_four_weights_add_up_to_one_and_mirror_each_other(float t)
    {
        Span<float> weights = stackalloc float[4], mirrored = stackalloc float[4];
        Resampling.Weights(t, weights);
        Resampling.Weights(1 - t, mirrored);

        Assert.Equal(1f, weights[0] + weights[1] + weights[2] + weights[3], 5);
        for (var tap = 0; tap < 4; tap++) Assert.Equal(weights[tap], mirrored[3 - tap], 5);
    }

    [Theory]
    [InlineData(40, 30, 64)]
    [InlineData(100, 100, 32)]
    public void A_picture_of_one_colour_stretches_to_that_colour(int width, int height, int size)
    {
        byte[] colour = [200, 30, 90];

        var stretched = Resampling.Stretch(Solid(width, height, colour, 255), size, [128, 128, 128]);

        Assert.All(Enumerable.Range(0, size * size), pixel => Assert.Equal(colour, stretched[(pixel * 3)..(pixel * 3 + 3)]));
    }

    [Fact]
    public void A_picture_lies_over_the_fill_as_much_as_its_alpha_lets_it_show()
    {
        byte[] colour = [200, 30, 90], fill = [10, 250, 128];
        const byte alpha = 64;

        var clear = Resampling.Stretch(Solid(20, 20, colour, 0), 16, fill);
        var half = Resampling.Stretch(Solid(20, 20, colour, alpha), 16, fill);

        Assert.Equal(fill, clear[..3]);
        for (var channel = 0; channel < 3; channel++) Assert.Equal((colour[channel] * alpha + fill[channel] * (255 - alpha)) / 255.0, half[channel], 1.0);
    }

    [Fact]
    public void Shrinking_by_area_averages_what_each_pixel_covers_and_growing_repeats_it()
    {
        float[] plane = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];

        var halved = Resampling.ByArea(plane, 4, 4, 2, 2);
        var doubled = Resampling.ByArea([1, 2, 3, 4], 2, 2, 4, 4);

        Assert.Equal([(0 + 1 + 4 + 5) / 4f, (2 + 3 + 6 + 7) / 4f, (8 + 9 + 12 + 13) / 4f, (10 + 11 + 14 + 15) / 4f], halved);
        Assert.Equal([1f, 1, 2, 2, 1, 1, 2, 2, 3, 3, 4, 4, 3, 3, 4, 4], doubled);
    }

    [Fact]
    public void Values_already_from_0_to_1_are_kept_and_logits_go_through_a_sigmoid()
    {
        float[] probabilities = [0, 0.25f, 1], logits = [-4, 0, 4];

        Assert.Equal([0, 0.25f, 1], Matting.Probabilities(probabilities));
        Assert.Equal(logits.Select(value => 1 / (1 + MathF.Exp(-value))), Matting.Probabilities([.. logits]));
    }

    internal static Picture Solid(int width, int height, byte[] colour, byte alpha)
    {
        var pixels = new byte[width * height * 4];
        for (var pixel = 0; pixel < width * height; pixel++)
        {
            colour.CopyTo(pixels, pixel * 4);
            pixels[pixel * 4 + 3] = alpha;
        }
        return new Picture(width, height, 4, pixels);
    }
}

/// <summary>
/// The plugin on ONNX Runtime's CPU build, which the tests carry, with networks written by hand (<see cref="TinyNetworks"/>):
/// a picture of one colour gives a matte of one value, which says what the network was handed and what was made of its output.
/// </summary>
public sealed class MattingTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-onnx-");
    private readonly OnnxPlugin plugin = new();

    public MattingTests() => plugin.LoadEngine(new DirectoryInfo(Path.Combine(AppContext.BaseDirectory, "runtimes", Rid, "native")), null, (_, _) => { });

    public void Dispose()
    {
        plugin.Unload();
        folder.Delete(recursive: true);
    }

    private static string Rid => $"{(OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux")}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";

    [Fact]
    public async Task Each_picture_gets_a_matte_of_its_own_size_in_the_jobs_order()
    {
        byte[] red = [255, 0, 0], grey = [102, 102, 102];
        double[] plain = [0, 0, 0], unit = [1, 1, 1];
        var model = await LoadAsync(TinyNetworks.Reducing(16, "ReduceMean"));
        var pictures = new[] { Picture(ResamplingTests.Solid(30, 20, red, 255)), Picture(ResamplingTests.Solid(9, 41, grey, 255)) };
        var context = new Context(Work(), CancellationToken.None);

        var result = await plugin.RunAsync(Job(model, new JsonObject { ["mean"] = Numbers(plain), ["deviation"] = Numbers(unit) }, pictures), context).OnlyAsync();

        var mattes = result.Output!["mattes"]!.AsArray();
        Assert.Equal(pictures.Length, result.Files.Count);
        Assert.Equal(pictures.Select(picture => picture.Name), mattes.Select(matte => matte!["picture"]!.GetValue<string>()));
        Assert.Equal([(30, 20), (9, 41)], mattes.Select(matte => (matte!["width"]!.GetValue<int>(), matte["height"]!.GetValue<int>())));
        AssertMatte(result.Files[0], 30, 20, red.Average(channel => channel / 255.0));
        AssertMatte(result.Files[1], 9, 41, grey.Average(channel => channel / 255.0));
        Assert.Equal(16, result.Parameters!["size"]!.GetValue<int>());
        Assert.All(context.Reported, progress => Assert.Equal(Matting.Stage, progress.Stage));
        Assert.Equal((pictures.Length, pictures.Length), (context.Reported[^1].Step, context.Reported[^1].Steps));
    }

    [Fact]
    public async Task Logits_are_normalised_by_the_models_defaults_and_go_through_a_sigmoid()
    {
        byte[] colour = [200, 100, 50];
        double[] mean = [0.5, 0.5, 0.5], deviation = [0.1, 0.1, 0.1];
        var model = await LoadAsync(TinyNetworks.Reducing(8, "ReduceMean"), new JsonObject { ["mean"] = Numbers(mean), ["deviation"] = Numbers(deviation) });

        var result = await plugin.RunAsync(Job(model, null, Picture(ResamplingTests.Solid(12, 12, colour, 255))), new Context(Work(), CancellationToken.None)).OnlyAsync();

        var logit = Enumerable.Range(0, 3).Average(channel => (colour[channel] / 255.0 - mean[channel]) / deviation[channel]);
        AssertMatte(result.Files[0], 12, 12, 1 / (1 + Math.Exp(-logit)));
    }

    [Fact]
    public async Task The_matte_is_the_networks_last_output_of_one_plane_and_transparency_shows_the_fill()
    {
        byte[] fill = [255, 0, 0];
        double[] plain = [0, 0, 0], unit = [1, 1, 1];
        var model = await LoadAsync(TinyNetworks.Reducing(8, "ReduceMean", "ReduceMax"));
        var input = new JsonObject { ["mean"] = Numbers(plain), ["deviation"] = Numbers(unit), ["fill"] = new JsonArray([.. fill.Select(channel => (JsonNode)channel)]) };

        var result = await plugin.RunAsync(Job(model, input, Picture(ResamplingTests.Solid(10, 10, [0, 0, 0], 0))), new Context(Work(), CancellationToken.None)).OnlyAsync();

        AssertMatte(result.Files[0], 10, 10, fill.Max() / 255.0);
    }

    [Fact]
    public async Task A_network_that_leaves_its_size_open_takes_the_models_size_or_the_plugins()
    {
        var model = await LoadAsync(TinyNetworks.Reducing(null, "ReduceMean"), new JsonObject { ["size"] = 64 });
        var picture = Picture(ResamplingTests.Solid(5, 5, [1, 2, 3], 255));

        var sized = await plugin.RunAsync(Job(model, null, picture), new Context(Work(), CancellationToken.None)).OnlyAsync();
        var unsized = await plugin.RunAsync(Job(model with { Defaults = null }, null, picture), new Context(Work(), CancellationToken.None)).OnlyAsync();

        Assert.Equal(64, sized.Parameters!["size"]!.GetValue<int>());
        Assert.Equal(MatteSettings.DefaultSize, unsized.Parameters!["size"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(new long[] { 1, 1, 8, 8 })]
    [InlineData(new long[] { 1, 3, 8, 4 })]
    [InlineData(new long[] { 1, 3, 8 })]
    public async Task A_network_that_doesnt_take_a_square_picture_fails_for_good(long[] shape)
    {
        var model = await LoadAsync(TinyNetworks.Passing([.. shape.Select(size => (long?)size)]));

        var failure = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(Job(model, null, Picture(ResamplingTests.Solid(4, 4, [1, 2, 3], 255))), new Context(Work(), CancellationToken.None)).OnlyAsync());

        Assert.False(failure.Retryable);
        Assert.NotEqual(Fields.Invalid("").Code, failure.Code);
    }

    [Fact]
    public async Task A_network_without_a_matte_among_its_outputs_fails_for_good()
    {
        var model = await LoadAsync(TinyNetworks.Passing(1, 3, 8, 8));

        var failure = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(Job(model, null, Picture(ResamplingTests.Solid(4, 4, [1, 2, 3], 255))), new Context(Work(), CancellationToken.None)).OnlyAsync());

        Assert.False(failure.Retryable);
    }

    [Fact]
    public async Task A_size_that_isnt_the_networks_own_or_a_job_without_pictures_is_invalid_input()
    {
        var model = await LoadAsync(TinyNetworks.Reducing(8, "ReduceMean"), new JsonObject { ["size"] = 64 });

        var wrongSize = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(Job(model, null, Picture(ResamplingTests.Solid(4, 4, [1, 2, 3], 255))), new Context(Work(), CancellationToken.None)).OnlyAsync());
        var noPictures = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(Job(model with { Defaults = null }, null), new Context(Work(), CancellationToken.None)).OnlyAsync());

        Assert.Equal(Fields.Invalid("").Code, wrongSize.Code);
        Assert.Equal(Fields.Invalid("").Code, noPictures.Code);
    }

    [Fact]
    public async Task A_file_that_isnt_a_network_fails_to_load_for_good()
    {
        var failure = await Assert.ThrowsAsync<PluginException>(() => LoadAsync("not a network"u8.ToArray()));

        Assert.False(failure.Retryable);
    }

    [Fact]
    public async Task A_cancelled_job_stops()
    {
        var model = await LoadAsync(TinyNetworks.Reducing(8, "ReduceMean"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plugin.RunAsync(Job(model, null, Picture(ResamplingTests.Solid(4, 4, [1, 2, 3], 255))), new Context(Work(), new CancellationToken(canceled: true))).OnlyAsync());
    }

    [Fact]
    public async Task A_network_finds_its_weights_beside_it_by_their_name_in_the_versions_folder()
    {
        byte[] colour = [200, 100, 50];
        float[] weights = [0.5f, 2, -1];
        var defaults = new JsonObject { ["mean"] = Numbers([0, 0, 0]), ["deviation"] = Numbers([1, 1, 1]) };
        var (network, data) = TinyNetworks.Weighing(8, weights, "model.onnx_data");
        var cache = new ModelCache(folder.CreateSubdirectory("cache"), 1 << 20);
        var files = new List<NamedFile>();
        foreach (var (path, bytes) in new[] { ("onnx/model.onnx", network), ("onnx/model.onnx_data", data!) })
        {
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            await File.WriteAllBytesAsync(cache.PathOf(sha256).FullName, bytes);
            files.Add(new NamedFile(path, sha256, bytes.Length, cache.PathOf(sha256)));
        }
        var named = await cache.LayOutAsync(files, files.Select(file => file.Sha256).ToHashSet(), CancellationToken.None);
        ModelFile In(DirectoryInfo at, string role, NamedFile file) => new(role, new FileInfo(Path.Combine(at.FullName, file.Path.Replace('/', Path.DirectorySeparatorChar))), file.Sha256);
        var model = new ModelFiles("my-matting-model", 1, [In(named, "model", files[0]), In(named, "data", files[1])], defaults, Folder: named);

        await plugin.LoadAsync(model, CancellationToken.None);
        var apart = await plugin.RunAsync(Job(model, null, Picture(ResamplingTests.Solid(6, 6, colour, 255))), new Context(Work(), CancellationToken.None)).OnlyAsync();
        var whole = await LoadAsync(TinyNetworks.Weighing(8, weights).Network, defaults);
        var inOne = await plugin.RunAsync(Job(whole, null, Picture(ResamplingTests.Solid(6, 6, colour, 255))), new Context(Work(), CancellationToken.None)).OnlyAsync();

        Assert.Equal(await File.ReadAllBytesAsync(inOne.Files[0].FullName), await File.ReadAllBytesAsync(apart.Files[0].FullName));
        Assert.NotEqual(await File.ReadAllBytesAsync(inOne.Files[0].FullName), await File.ReadAllBytesAsync((await plugin.RunAsync(Job(await LoadAsync(TinyNetworks.Weighing(8, [1, 1, 1]).Network, defaults), null, Picture(ResamplingTests.Solid(6, 6, colour, 255))), new Context(Work(), CancellationToken.None)).OnlyAsync()).Files[0].FullName));
        // Without its weights beside it, the network doesn't load; nor with them, in a version that names none of its files.
        var alone = await cache.LayOutAsync([files[0]], files.Select(file => file.Sha256).ToHashSet(), CancellationToken.None);
        await Assert.ThrowsAsync<PluginException>(() => plugin.LoadAsync(new ModelFiles("my-matting-model", 2, [In(alone, "model", files[0])], defaults, Folder: alone), CancellationToken.None));
        var unnamed = await Assert.ThrowsAsync<PluginException>(() => plugin.LoadAsync(model with { Files = [In(cache.Folder, "model", files[0] with { Path = files[0].Sha256 }), In(cache.Folder, "data", files[1] with { Path = files[1].Sha256 })], Folder = null }, CancellationToken.None));
        Assert.False(unnamed.Retryable);
    }

    [Fact]
    public async Task A_model_of_another_kind_of_file_doesnt_load()
    {
        var file = new FileInfo(Path.Combine(folder.FullName, "network.onnx"));
        await File.WriteAllBytesAsync(file.FullName, TinyNetworks.Reducing(8, "ReduceMean"));

        await Assert.ThrowsAsync<PluginException>(() => plugin.LoadAsync(new ModelFiles("my-matting-model", 1, [new ModelFile("model", file, new string('a', 64)), new ModelFile("vae", file, new string('b', 64))]), CancellationToken.None));
    }

    private static void AssertMatte(FileInfo file, int width, int height, double value)
    {
        var matte = ImageResult.FromMemory(File.ReadAllBytes(file.FullName), ColorComponents.Grey);
        Assert.Equal((width, height), (matte.Width, matte.Height));
        Assert.All(matte.Data, pixel => Assert.Equal(value * 255, pixel, 1.0));
    }

    private async Task<ModelFiles> LoadAsync(byte[] network, JsonNode? defaults = null)
    {
        var file = new FileInfo(Path.Combine(folder.FullName, $"network-{Guid.NewGuid():N}.onnx"));
        await File.WriteAllBytesAsync(file.FullName, network);
        var model = new ModelFiles("my-matting-model", 1, [new ModelFile("model", file, Convert.ToHexStringLower(SHA256.HashData(network)))], defaults);
        await plugin.LoadAsync(model, CancellationToken.None);
        return model;
    }

    /// <summary>A picture as a job's input file: a PNG named by its sha256.</summary>
    private FileInfo Picture(Picture picture)
    {
        var png = ImageFiles.Png(picture, []);
        var file = new FileInfo(Path.Combine(folder.FullName, Convert.ToHexStringLower(SHA256.HashData(png))));
        File.WriteAllBytes(file.FullName, png);
        return file;
    }

    private DirectoryInfo Work() => folder.CreateSubdirectory($"work-{Guid.NewGuid():N}");

    private static Job Job(ModelFiles model, JsonNode? input, params FileInfo[] pictures) => OneTodo.Job($"job-{Guid.NewGuid():N}", "image.matte", input, pictures, model, 1, null);

    private static JsonArray Numbers(double[] values) => new([.. values.Select(value => (JsonNode)value)]);

    private sealed class Context(DirectoryInfo work, CancellationToken cancellation) : IJobContext
    {
        public List<Progress> Reported { get; } = [];
        public CancellationToken Cancellation => cancellation;
        public DirectoryInfo WorkDirectory => work;
        public void Report(Progress progress) => Reported.Add(progress);
    }
}

/// <summary>The release of ONNX Runtime the plugin pins, and the build each machine gets of it.</summary>
public sealed class OnnxReleaseTests
{
    private static readonly EngineRelease Release = OnnxPlugin.PinnedRelease;

    private static readonly Platform[] WithCuda = [new(EngineOs.Windows, Architecture.X64), new(EngineOs.Linux, Architecture.X64)];

    private static Gpu Nvidia(string? cuda, string? capability) => new("my GPU", ["cuda", "vulkan"], 16, null, cuda is null ? null : Version.Parse(cuda), capability is null ? null : Version.Parse(capability));

    private static string Rid => $"{(OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux")}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";

    /// <summary>
    /// A newer managed API asks the native library for a version of its C API that the pinned release lacks, and the plugin
    /// stays off on every peon; a newer native library in the tests would hide that, since it serves the older API too.
    /// </summary>
    [Fact]
    public void The_managed_API_the_worker_carries_and_the_native_library_the_tests_load_are_of_the_pinned_release()
    {
        var engine = new OnnxPlugin().LoadEngine(new DirectoryInfo(Path.Combine(AppContext.BaseDirectory, "runtimes", Rid, "native")), null, (_, _) => { });

        Assert.Equal(Release.Tag, OnnxRuntimeEngine.ManagedVersion);
        Assert.Equal(Release.Tag, engine.Version);
    }

    [Fact]
    public void Windows_and_Linux_on_x64_have_a_CUDA_build_for_CUDA_13_and_one_for_CUDA_12_beside_the_CPU_one_each_checked_by_its_hash()
    {
        Assert.Equal(WithCuda, Release.Builds.Where(build => build.Backend == EngineBackend.Cuda).Select(build => build.Platform).Distinct());
        foreach (var system in WithCuda)
        {
            var builds = Release.For(system).ToList();
            Assert.Equal([12, 13], builds.Where(build => build.Backend == EngineBackend.Cuda).Select(build => build.Cuda!.Cuda).Order());
            Assert.Single(builds, build => build.Backend == EngineBackend.Cpu);
            Assert.Equal(builds.Count, builds.Select(build => build.Name).Distinct().Count());
        }
        var archives = Release.Builds.SelectMany(build => build.Archives).ToList();
        Assert.All(archives, archive =>
        {
            Assert.Matches("^[0-9a-f]{64}$", archive.Sha256);
            Assert.True(archive.Size > 0);
            Assert.NotEmpty(archive.Take!);
        });
        Assert.Equal(archives.Count, archives.Select(archive => archive.Url).Distinct().Count());
    }

    [Theory]
    [InlineData("13.3", "8.9", 13)]
    [InlineData("13.0", "7.5", 13)]
    [InlineData("12.9", "8.9", 12)]
    [InlineData("12.0", "7.5", 12)]
    [InlineData(null, null, 13)]
    public void An_NVIDIA_GPU_gets_the_newest_CUDA_build_its_driver_runs_and_is_offered_the_CPU_one(string? cuda, string? capability, int chosen)
    {
        foreach (var system in WithCuda)
        {
            var choice = EngineChooser.Choose(Release, system, [Nvidia(cuda, capability)]);

            Assert.Equal(chosen, choice.Build?.Cuda?.Cuda);
            Assert.Contains(choice.Others, build => build.Backend == EngineBackend.Cpu);
        }
    }

    [Theory]
    [InlineData("13.1", "7.0")]
    [InlineData("13.0", "6.1")]
    [InlineData("12.4", "5.2")]
    [InlineData("11.8", "8.9")]
    public void An_NVIDIA_GPU_no_CUDA_build_runs_on_gets_the_CPU_build_and_is_told_why(string cuda, string capability)
    {
        foreach (var system in WithCuda)
        {
            var choice = EngineChooser.Choose(Release, system, [Nvidia(cuda, capability)]);

            Assert.Equal(EngineBackend.Cpu, choice.Build?.Backend);
            Assert.Contains(Version.Parse(cuda).Major < 12 ? cuda : capability, choice.Why, StringComparison.Ordinal);
        }
    }
}
