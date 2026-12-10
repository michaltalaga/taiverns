using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using StbImageSharp;
using Taiverns.Client;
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

    // ModelProto: ir_version 1, opset_import 8 (an operator set's domain 1 and version 2), graph 7.
    private static byte[] Model(Proto[] nodes, Proto input, Proto[] outputs) => new Proto()
        .Varint(1, 8)
        .Message(8, new Proto().Text(1, "").Varint(2, 13))
        .Message(7, Graph(nodes, input, outputs))
        .ToArray();

    // GraphProto: node 1, name 2, input 11, output 12.
    private static Proto Graph(Proto[] nodes, Proto input, Proto[] outputs)
    {
        var graph = new Proto();
        foreach (var node in nodes) graph.Message(1, node);
        graph.Text(2, "tiny").Message(11, input);
        foreach (var output in outputs) graph.Message(12, output);
        return graph;
    }

    // NodeProto: input 1, output 2, op_type 4, attribute 5.
    private static Proto Node(string operation, string input, string output, Proto? attribute = null)
    {
        var node = new Proto().Text(1, input).Text(2, output).Text(4, operation);
        return attribute is null ? node : node.Message(5, attribute);
    }

    // AttributeProto: name 1, ints 8, type 20 (7 for ints).
    private static Proto Ints(string name, params long[] values)
    {
        var attribute = new Proto().Text(1, name);
        foreach (var value in values) attribute.Varint(8, value);
        return attribute.Varint(20, 7);
    }

    // ValueInfoProto: name 1, type 2. TypeProto: tensor_type 1. Its elem_type 1 (1 for floats) and shape 2. A dimension: dim_value 1 or dim_param 2.
    private static Proto Value(string name, params long?[] shape)
    {
        var dimensions = new Proto();
        foreach (var size in shape) dimensions.Message(1, size is { } value ? new Proto().Varint(1, value) : new Proto().Text(2, "side"));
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

    public MattingTests() => plugin.LoadEngine(new DirectoryInfo(Path.Combine(AppContext.BaseDirectory, "runtimes", Rid, "native")), null, _ => { });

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
