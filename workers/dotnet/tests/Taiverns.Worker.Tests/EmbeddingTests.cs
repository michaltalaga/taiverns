using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.ML.OnnxRuntime.Tensors;
using Taiverns.Client;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.Onnx;

namespace Taiverns.Worker.Tests;

public sealed class EmbedSettingsTests
{
    [Fact]
    public void Without_settings_the_short_side_is_scaled_and_the_vector_is_the_networks_own()
    {
        var settings = EmbedSettings.Parse(null, null);

        Assert.Equal(EmbedResize.ShortSide, settings.Resize);
        Assert.Null(settings.Size);
        Assert.Null(settings.Crop);
        Assert.Equal(1, settings.Patch);
        Assert.Equal(EmbedFit.Crop, settings.Fit);
        Assert.Equal(MatteSettings.MidGrey, settings.Fill);
        Assert.Equal(MatteSettings.ImageNetMean, settings.Mean);
        Assert.Equal(MatteSettings.ImageNetDeviation, settings.Deviation);
        Assert.False(settings.Bgr);
        Assert.Null(settings.Output);
        Assert.Null(settings.Pooling);
        Assert.Equal(0, settings.Skip);
        Assert.False(settings.L2);
    }

    [Fact]
    public void The_input_wins_setting_by_setting_over_the_models_defaults()
    {
        var defaults = new JsonObject { ["size"] = 518, ["patch"] = 14, ["pooling"] = "mean", ["skip"] = 1, ["l2"] = true, ["channels"] = "bgr" };

        var settings = EmbedSettings.Parse(new JsonObject { ["size"] = 224, ["pooling"] = "cls" }, defaults);

        Assert.Equal(224, settings.Size);
        Assert.Equal(EmbedPooling.Cls, settings.Pooling);
        Assert.Equal(14, settings.Patch);
        Assert.Equal(1, settings.Skip);
        Assert.True(settings.L2);
        Assert.True(settings.Bgr);
    }

    [Fact]
    public void The_record_runs_the_todo_again_as_it_ran()
    {
        var input = new JsonObject { ["resize"] = "square", ["size"] = 336, ["crop"] = 320, ["patch"] = 16, ["fit"] = "pad", ["fill"] = new JsonArray(1, 2, 3), ["mean"] = new JsonArray(0.5, 0.5, 0.5), ["deviation"] = new JsonArray(0.25, 0.5, 0.75), ["channels"] = "bgr", ["output"] = "tokens", ["pooling"] = "mean", ["skip"] = 5, ["l2"] = true };
        var settings = EmbedSettings.Parse(input, null);

        var parameters = settings.Parameters(336, 320, "tokens", EmbedPooling.Mean, 320, 320);
        parameters.Remove("width");
        parameters.Remove("height");
        var again = EmbedSettings.Parse(parameters, null);

        Assert.Equal(EmbedSettings.Keys.Order(), parameters.Select(field => field.Key).Order());
        Assert.Equivalent(settings, again, strict: true);
    }

    [Theory]
    [InlineData("""{"resize":"circle"}""", null)]
    [InlineData("""{"size":8}""", null)]
    [InlineData("""{"crop":5000}""", null)]
    [InlineData("""{"patch":0}""", null)]
    [InlineData("""{"fit":"stretch"}""", null)]
    [InlineData("""{"fill":[1,2,3.5]}""", null)]
    [InlineData("""{"mean":[0.5,0.5]}""", null)]
    [InlineData("""{"deviation":[0,1,1]}""", null)]
    [InlineData("""{"channels":"rgba"}""", null)]
    [InlineData("""{"output":3}""", null)]
    [InlineData("""{"pooling":"max"}""", null)]
    [InlineData("""{"skip":-1}""", null)]
    [InlineData("""{"l2":"yes"}""", null)]
    [InlineData("""{"colour":"red"}""", null)]
    [InlineData(null, """{"normalize":true}""")]
    [InlineData("""[224]""", null)]
    public void Settings_the_plugin_cant_read_fail_as_invalid_input(string? input, string? defaults)
    {
        var failure = Assert.Throws<PluginException>(() => EmbedSettings.Parse(input is null ? null : JsonNode.Parse(input), defaults is null ? null : JsonNode.Parse(defaults)));

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
        Assert.False(failure.Retryable);
    }
}

public sealed class EmbedFrameTests
{
    [Theory]
    [InlineData(640, 480, 224, 14)]
    [InlineData(480, 640, 224, 14)]
    [InlineData(2000, 333, 518, 14)]
    [InlineData(100, 100, 256, 16)]
    public void The_short_side_is_scaled_to_the_size_and_each_side_cut_from_the_middle_to_a_multiple_of_the_patch(int width, int height, int size, int patch)
    {
        var frame = Embedding.FrameOf(width, height, Settings(new JsonObject { ["size"] = size, ["patch"] = patch }), null, null);

        Assert.Equal(size, Math.Min(frame.Width, frame.Height));
        Assert.Equal((double)width / height, (double)frame.Width / frame.Height, 0.01);
        foreach (var (side, window, from) in new[] { (frame.Width, frame.ToWidth, frame.Left), (frame.Height, frame.ToHeight, frame.Top) })
        {
            Assert.Equal(0, window % patch);
            Assert.InRange(side - window, 0, patch - 1);
            Assert.Equal((side - window) / 2, from);
        }
    }

    [Fact]
    public void Padding_makes_each_side_the_multiple_above_with_the_picture_in_the_middle()
    {
        var frame = Embedding.FrameOf(640, 480, Settings(new JsonObject { ["size"] = 100, ["patch"] = 16, ["fit"] = "pad" }), null, null);

        foreach (var (side, window, from) in new[] { (frame.Width, frame.ToWidth, frame.Left), (frame.Height, frame.ToHeight, frame.Top) })
        {
            Assert.Equal(0, window % 16);
            Assert.InRange(window - side, 0, 15);
            Assert.Equal(-((window - side) / 2), from);
        }
    }

    [Fact]
    public void A_square_resize_stretches_the_picture_and_a_crop_cuts_the_middle_square()
    {
        var square = Embedding.FrameOf(640, 480, Settings(new JsonObject { ["resize"] = "square", ["size"] = 64 }), null, null);
        var cropped = Embedding.FrameOf(640, 480, Settings(new JsonObject { ["size"] = 256, ["crop"] = 224 }), null, null);

        Assert.Equal((64, 64, 64, 64, 0, 0), (square.Width, square.Height, square.ToWidth, square.ToHeight, square.Left, square.Top));
        Assert.Equal((224, 224), (cropped.ToWidth, cropped.ToHeight));
        Assert.Equal(((cropped.Width - 224) / 2, (cropped.Height - 224) / 2), (cropped.Left, cropped.Top));
    }

    [Fact]
    public void A_network_that_fixes_its_size_gets_it_and_a_crop_of_another_size_is_invalid()
    {
        var fixedSquare = Embedding.FrameOf(640, 480, Settings(null), 96, 96);
        var oneSideFixed = Embedding.FrameOf(640, 480, Settings(new JsonObject { ["patch"] = 8 }), null, 64);

        Assert.Equal((96, 96, 96), (fixedSquare.Size, fixedSquare.ToWidth, fixedSquare.ToHeight));
        Assert.Equal(96, fixedSquare.Crop);
        Assert.Equal(64, oneSideFixed.ToHeight);
        Assert.Equal(0, oneSideFixed.ToWidth % 8);
        var failure = Assert.Throws<PluginException>(() => Embedding.FrameOf(640, 480, Settings(new JsonObject { ["crop"] = 64 }), 96, 96));
        Assert.Equal(Fields.Invalid("").Code, failure.Code);
    }

    private static EmbedSettings Settings(JsonNode? input) => EmbedSettings.Parse(input, null);
}

public sealed class EmbedResizeTests
{
    [Theory]
    [InlineData(40, 30, 16, 12)]
    [InlineData(10, 10, 37, 37)]
    public void A_picture_of_one_colour_resizes_to_that_colour(int width, int height, int toWidth, int toHeight)
    {
        byte[] colour = [200, 30, 90];

        var resized = Resampling.Resize(ResamplingTests.Solid(width, height, colour, 255), toWidth, toHeight, 0, 0, toWidth, toHeight, [128, 128, 128]);

        Assert.All(Enumerable.Range(0, toWidth * toHeight), pixel => Assert.Equal(colour, resized[(pixel * 3)..(pixel * 3 + 3)]));
    }

    [Fact]
    public void Shrinking_weighs_all_a_pixel_covers_so_fine_detail_averages_rather_than_aliasing()
    {
        const int Side = 64, To = 8;
        var pixels = new byte[Side * Side * 4];
        for (var pixel = 0; pixel < Side * Side; pixel++)
        {
            var white = (pixel % Side + pixel / Side) % 2 == 0 ? (byte)255 : (byte)0;
            (pixels[pixel * 4], pixels[pixel * 4 + 1], pixels[pixel * 4 + 2], pixels[pixel * 4 + 3]) = (white, white, white, 255);
        }

        var resized = Resampling.Resize(new Picture(Side, Side, 4, pixels), To, To, 0, 0, To, To, [0, 0, 0]);

        Assert.All(resized, value => Assert.Equal(127.5, value, 2.0));
    }

    [Fact]
    public void Transparency_shows_the_fill_and_so_does_a_window_past_the_picture()
    {
        byte[] colour = [200, 30, 90], fill = [10, 250, 128];
        const byte Alpha = 64;

        var half = Resampling.Resize(ResamplingTests.Solid(20, 20, colour, Alpha), 10, 10, 0, 0, 10, 10, fill);
        var padded = Resampling.Resize(ResamplingTests.Solid(20, 20, colour, 255), 10, 10, -3, 0, 16, 10, fill);

        for (var channel = 0; channel < 3; channel++) Assert.Equal((colour[channel] * Alpha + fill[channel] * (255 - Alpha)) / 255.0, half[channel], 1.0);
        Assert.Equal(fill, padded[..3]);
        Assert.Equal(colour, padded[(3 * 3)..(3 * 3 + 3)]);
        Assert.Equal(fill, padded[(13 * 3)..(13 * 3 + 3)]);
    }

    [Theory]
    [InlineData(100, 7)]
    [InlineData(7, 100)]
    [InlineData(50, 50)]
    public void Each_pixels_weights_add_up_to_one(int length, int size)
    {
        var taps = Resampling.Coefficients(length, size, 0, size);

        Assert.All(taps, kernel => Assert.Equal(1f, kernel!.Weights.Sum(), 4));
        Assert.Equal(1, Resampling.Bicubic(0));
        Assert.Equal(0, Resampling.Bicubic(1));
        Assert.Equal(0, Resampling.Bicubic(2));
    }
}

public sealed class EmbedVectorTests
{
    [Fact]
    public void Each_channel_is_normalised_by_its_own_mean_and_deviation_in_the_networks_order()
    {
        byte[] rgb = [255, 51, 102];
        var settings = EmbedSettings.Parse(new JsonObject { ["mean"] = new JsonArray(0.5, 0.1, 0.2), ["deviation"] = new JsonArray(0.5, 0.25, 0.1) }, null);
        double[] expected = [(1 - 0.5) / 0.5, (0.2 - 0.1) / 0.25, (0.4 - 0.2) / 0.1];

        var rgbPlanes = Embedding.Planes(rgb, 1, 1, settings);
        var bgrPlanes = Embedding.Planes(rgb, 1, 1, settings with { Bgr = true });

        Assert.Equal(expected, rgbPlanes.Select(value => (double)value), new Tolerance(1e-5));
        Assert.Equal(Enumerable.Reverse(expected), bgrPlanes.Select(value => (double)value), new Tolerance(1e-5));
    }

    [Fact]
    public void Tokens_give_their_first_or_their_mean_past_those_skipped_and_a_pooled_output_is_kept_as_it_is()
    {
        float[] tokens = [1, 2, 10, 20, 30, 40];
        var output = new Output("tokens", [1, 3, 2], tokens);

        var (first, firstPooling) = Embedding.Pool(output, Settings(null));
        var (mean, _) = Embedding.Pool(output, Settings(new JsonObject { ["pooling"] = "mean" }));
        var (skipped, _) = Embedding.Pool(output, Settings(new JsonObject { ["pooling"] = "mean", ["skip"] = 1 }));
        var (pooled, pooledPooling) = Embedding.Pool(new Output("pooled", [1, 4, 1, 1], [5, 6, 7, 8]), Settings(null));

        Assert.Equal(EmbedPooling.Cls, firstPooling);
        Assert.Equal([1f, 2], first);
        Assert.Equal([(1 + 10 + 30) / 3f, (2 + 20 + 40) / 3f], mean);
        Assert.Equal([(10 + 30) / 2f, (20 + 40) / 2f], skipped);
        Assert.Equal(EmbedPooling.Pooled, pooledPooling);
        Assert.Equal([5f, 6, 7, 8], pooled);
    }

    [Theory]
    [InlineData(new long[] { 1, 3, 2 }, """{"pooling":"pooled"}""")]
    [InlineData(new long[] { 1, 3, 2 }, """{"pooling":"mean","skip":3}""")]
    [InlineData(new long[] { 1, 6 }, """{"pooling":"cls"}""")]
    [InlineData(new long[] { 1, 6 }, """{"pooling":"mean"}""")]
    [InlineData(new long[] { 1, 1, 2, 3 }, null)]
    [InlineData(new long[] { 2, 3 }, null)]
    public void A_pooling_that_doesnt_fit_the_outputs_shape_is_invalid_input(long[] shape, string? input)
    {
        var failure = Assert.Throws<PluginException>(() => Embedding.Pool(new Output("out", shape, new float[6]), Settings(input is null ? null : JsonNode.Parse(input))));

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
    }

    [Fact]
    public void L2_scales_the_vector_to_a_length_of_one_and_leaves_zeros_alone()
    {
        float[] vector = [3, 4, 12], zeros = [0, 0];

        Embedding.ToUnitLength(vector);
        Embedding.ToUnitLength(zeros);

        Assert.Equal([3 / 13f, 4 / 13f, 12 / 13f], vector);
        Assert.Equal([0f, 0], zeros);
    }

    [Fact]
    public void The_vector_comes_back_bit_for_bit_in_a_third_more_than_its_bytes()
    {
        float[] vector = [1 / 3f, -0f, float.Epsilon, float.MaxValue, float.NegativeInfinity, 1.17549435e-38f, 123456.789f];

        var encoded = Embedding.Encode(vector);
        var decoded = Embedding.Decode(encoded);

        Assert.Equal(vector.Select(BitConverter.SingleToInt32Bits), decoded.Select(BitConverter.SingleToInt32Bits));
        Assert.Equal((vector.Length * sizeof(float) + 2) / 3 * 4, encoded.Length);
    }

    private static EmbedSettings Settings(JsonNode? input) => EmbedSettings.Parse(input, null);

    private sealed class Tolerance(double within) : IEqualityComparer<double>
    {
        public bool Equals(double x, double y) => Math.Abs(x - y) <= within;
        public int GetHashCode(double value) => 0;
    }
}

/// <summary>
/// <c>image.embed</c> through the plugin, on ONNX Runtime's CPU build, which the tests carry, with a network written by hand
/// that hands back each pixel as a token (<see cref="TinyNetworks.Tokens"/>): with no normalisation, a token is the
/// picture's colour as the network saw it, from 0 to 1.
/// </summary>
public sealed class EmbeddingTests : IDisposable
{
    private static readonly JsonObject Plain = new() { ["mean"] = new JsonArray(0, 0, 0), ["deviation"] = new JsonArray(1, 1, 1) };

    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-embed-");
    private readonly OnnxPlugin plugin = new();

    public EmbeddingTests() => plugin.LoadEngine(new DirectoryInfo(Path.Combine(AppContext.BaseDirectory, "runtimes", Rid, "native")), null, (_, _) => { });

    public void Dispose()
    {
        plugin.Unload();
        folder.Delete(recursive: true);
    }

    private static string Rid => $"{(OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux")}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";

    [Fact]
    public async Task Each_todo_gets_its_pictures_vector_by_its_own_settings_over_the_models()
    {
        var model = await LoadAsync(TinyNetworks.Tokens(), Defaults(new JsonObject { ["size"] = 16 }));
        var halves = Picture(Halves(40, 20, [255, 0, 0], [0, 0, 255]));
        var context = new Context(Work(), CancellationToken.None);
        JsonNode?[] inputs = [null, new JsonObject { ["pooling"] = "mean" }, new JsonObject { ["output"] = "pooled" }, new JsonObject { ["size"] = 24 }];

        var result = await plugin.RunAsync(Job(model, [.. inputs.Select(input => (input, new[] { halves }))]), context);

        var vectors = result.Todos.Select(todo => Embedding.Decode(todo.Output!["embedding"]!.GetValue<string>())).ToList();
        Assert.All(result.Todos, todo => Assert.Null(todo.Error));
        Assert.All(result.Todos.Zip(vectors), pair => Assert.Equal(pair.Second.Length, pair.First.Output!["dimensions"]!.GetValue<int>()));
        Assert.Equal([1f, 0, 0], vectors[0]);
        Assert.Equal([0.5, 0, 0.5], vectors[1].Select(value => (double)value), new Near(0.03));
        Assert.Equal(vectors[1].Select(value => (double)value), vectors[2].Select(value => (double)value), new Near(1e-5));
        Assert.Equal(("cls", "mean", "pooled"), (Pooling(result, 0), Pooling(result, 1), Pooling(result, 2)));
        Assert.Equal((32, 16), Size(result, 0));
        Assert.Equal((48, 24), Size(result, 3));
        Assert.Equal(inputs.Length, context.Reported.Select(progress => progress.Todo).Distinct().Count());
        Assert.All(context.Reported, progress => Assert.Equal(Embedding.Stage, progress.Stage));
    }

    [Fact]
    public async Task L2_and_the_channels_order_come_from_the_models_defaults()
    {
        var model = await LoadAsync(TinyNetworks.Tokens(), Defaults(new JsonObject { ["size"] = 16, ["l2"] = true, ["channels"] = "bgr" }));
        byte[] colour = [200, 100, 50];

        var todo = await plugin.RunAsync(Job(model, (null, [Picture(ResamplingTests.Solid(10, 10, colour, 255))])), new Context(Work(), CancellationToken.None)).OnlyAsync();

        var vector = Embedding.Decode(todo.Output!["embedding"]!.GetValue<string>());
        var length = Math.Sqrt(colour.Sum(channel => (double)channel * channel));
        Assert.Equal(1, Math.Sqrt(vector.Sum(value => (double)value * value)), 5);
        Assert.Equal(Enumerable.Reverse(colour).Select(channel => channel / length), vector.Select(value => (double)value), new Near(1e-5));
    }

    [Fact]
    public async Task A_network_of_a_fixed_size_takes_its_middle_square_at_that_size()
    {
        var model = await LoadAsync(TinyNetworks.Tokens(6, 6), Defaults(null));

        var todo = await plugin.RunAsync(Job(model, (null, [Picture(Halves(30, 10, [255, 0, 0], [0, 0, 255]))])), new Context(Work(), CancellationToken.None)).OnlyAsync();

        Assert.Equal((6, 6), (todo.Parameters!["width"]!.GetValue<int>(), todo.Parameters["height"]!.GetValue<int>()));
        Assert.Equal(6, todo.Parameters["crop"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_todo_of_no_picture_or_of_two_fails_alone_as_invalid_input()
    {
        var model = await LoadAsync(TinyNetworks.Tokens(), Defaults(new JsonObject { ["size"] = 16 }));
        var picture = Picture(ResamplingTests.Solid(10, 10, [1, 2, 3], 255));

        var result = await plugin.RunAsync(Job(model, (null, []), (null, [picture]), (null, [picture, picture])), new Context(Work(), CancellationToken.None));

        Assert.Equal(Fields.Invalid("").Code, result.Todos[0].Error?.Code);
        Assert.Null(result.Todos[1].Error);
        Assert.Equal(Fields.Invalid("").Code, result.Todos[2].Error?.Code);
    }

    [Fact]
    public async Task An_output_that_isnt_an_embedding_or_isnt_the_networks_is_invalid_input()
    {
        var passing = await LoadAsync(TinyNetworks.Passing(1, 3, null, null), Defaults(new JsonObject { ["size"] = 16 }));
        var picture = Picture(ResamplingTests.Solid(10, 10, [1, 2, 3], 255));

        var picturesShape = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(Job(passing, (null, [picture])), new Context(Work(), CancellationToken.None)).OnlyAsync());
        var tokens = await LoadAsync(TinyNetworks.Tokens(), Defaults(new JsonObject { ["size"] = 16 }));
        var unknown = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(Job(tokens, (new JsonObject { ["output"] = "logits" }, [picture])), new Context(Work(), CancellationToken.None)).OnlyAsync());

        Assert.Equal(Fields.Invalid("").Code, picturesShape.Code);
        Assert.Equal(Fields.Invalid("").Code, unknown.Code);
    }

    [Fact]
    public async Task A_network_that_takes_no_picture_fails_for_good()
    {
        var model = await LoadAsync(TinyNetworks.Passing(1, 3, 8), Defaults(null));

        var failure = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(Job(model, (null, [Picture(ResamplingTests.Solid(4, 4, [1, 2, 3], 255))])), new Context(Work(), CancellationToken.None)).OnlyAsync());

        Assert.False(failure.Retryable);
        Assert.NotEqual(Fields.Invalid("").Code, failure.Code);
    }

    [Fact]
    public async Task A_cancelled_job_stops()
    {
        var model = await LoadAsync(TinyNetworks.Tokens(), Defaults(new JsonObject { ["size"] = 16 }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plugin.RunAsync(Job(model, (null, [Picture(ResamplingTests.Solid(4, 4, [1, 2, 3], 255))])), new Context(Work(), new CancellationToken(canceled: true))));
    }

    [Fact]
    public void The_plugin_runs_both_kinds()
    {
        Assert.Contains(OnnxPlugin.Embed, plugin.Kinds);
        Assert.Contains(OnnxPlugin.Matte, plugin.Kinds);
    }

    private static string Pooling(JobResult result, int todo) => result.Todos[todo].Parameters!["pooling"]!.GetValue<string>();

    private static (int, int) Size(JobResult result, int todo) => (result.Todos[todo].Parameters!["width"]!.GetValue<int>(), result.Todos[todo].Parameters!["height"]!.GetValue<int>());

    /// <summary>The plain normalisation, so that a token is a colour from 0 to 1, with the model's other defaults.</summary>
    private static JsonObject Defaults(JsonObject? more)
    {
        var defaults = (JsonObject)Plain.DeepClone();
        foreach (var (key, value) in more ?? []) defaults[key] = value?.DeepClone();
        return defaults;
    }

    /// <summary>A picture whose left half is one colour and whose right half is another.</summary>
    private static Picture Halves(int width, int height, byte[] left, byte[] right)
    {
        var pixels = new byte[width * height * 4];
        for (var pixel = 0; pixel < width * height; pixel++)
        {
            (pixel % width < width / 2 ? left : right).CopyTo(pixels, pixel * 4);
            pixels[pixel * 4 + 3] = 255;
        }
        return new Picture(width, height, 4, pixels);
    }

    private async Task<ModelFiles> LoadAsync(byte[] network, JsonNode? defaults)
    {
        var file = new FileInfo(Path.Combine(folder.FullName, $"network-{Guid.NewGuid():N}.onnx"));
        await File.WriteAllBytesAsync(file.FullName, network);
        var model = new ModelFiles("my-embedding-model", 1, [new ModelFile("model", file, Convert.ToHexStringLower(SHA256.HashData(network)))], defaults);
        await plugin.LoadAsync(model, CancellationToken.None);
        return model;
    }

    /// <summary>A picture as a todo's input file: a PNG named by its sha256.</summary>
    private FileInfo Picture(Picture picture)
    {
        var png = ImageFiles.Png(picture, []);
        var file = new FileInfo(Path.Combine(folder.FullName, Convert.ToHexStringLower(SHA256.HashData(png))));
        File.WriteAllBytes(file.FullName, png);
        return file;
    }

    private DirectoryInfo Work() => folder.CreateSubdirectory($"work-{Guid.NewGuid():N}");

    private static Job Job(ModelFiles model, params (JsonNode? Input, FileInfo[] Pictures)[] todos) =>
        new($"job-{Guid.NewGuid():N}", OnnxPlugin.Embed, [.. todos.Select((todo, index) => new Todo(index + 1, todo.Input, todo.Pictures))], model, 1, null);

    private sealed class Near(double within) : IEqualityComparer<double>
    {
        public bool Equals(double x, double y) => Math.Abs(x - y) <= within;
        public int GetHashCode(double value) => 0;
    }

    private sealed class Context(DirectoryInfo work, CancellationToken cancellation) : IJobContext
    {
        public List<Progress> Reported { get; } = [];
        public CancellationToken Cancellation => cancellation;
        public DirectoryInfo WorkDirectory => work;
        public void Report(Progress progress) => Reported.Add(progress);
    }
}
