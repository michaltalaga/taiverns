using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using StbImageSharp;
using Taiverns.Client;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.StableDiffusionCpp;
using static Taiverns.Worker.Plugins.StableDiffusionCpp.Native;

namespace Taiverns.Worker.Tests;

public sealed class ImageRequestTests
{
    [Fact]
    public void The_input_wins_over_the_models_defaults_which_fill_in_the_rest()
    {
        var (prefix, prompt, steps, ownSteps, cfg, sampler) = ("in the style of a woodcut, ", "turn it into a watercolour", 8, 20, 2.5, "euler");
        var defaults = new JsonObject { ["promptPrefix"] = prefix, ["steps"] = steps, ["cfg"] = cfg, ["sampler"] = sampler };

        var request = ImageRequest.Parse(new JsonObject { ["prompt"] = prompt, ["steps"] = ownSteps, ["seed"] = 42 }, defaults);

        Assert.Equal(prefix + prompt, request.Prompt);
        Assert.Equal(ownSteps, request.Steps);
        Assert.Equal(cfg, request.Cfg);
        Assert.Equal(sampler, request.Sampler);
        Assert.Equal(42, request.Seed);
        Assert.Null(request.Scheduler);
    }

    [Fact]
    public void Numbers_read_the_same_off_the_wire_as_made_in_code()
    {
        var wire = ImageRequest.Parse(JsonNode.Parse("""{"prompt":"a lighthouse","cfg":3.5,"steps":12,"seed":9007199254740993}"""), null);
        var code = ImageRequest.Parse(new JsonObject { ["prompt"] = "a lighthouse", ["cfg"] = 3.5, ["steps"] = 12L, ["seed"] = 9007199254740993L }, null);

        Assert.Equal((wire.Cfg, wire.Steps, wire.Seed), (code.Cfg, code.Steps, code.Seed));
        Assert.Equal(9007199254740993L, wire.Seed);
    }

    [Theory]
    [InlineData("""{"steps":4}""", null)]
    [InlineData("""{"prompt":"  "}""", null)]
    [InlineData("""{"prompt":"a cat","colour":"red"}""", null)]
    [InlineData("""{"prompt":"a cat","width":512}""", null)]
    [InlineData("""{"prompt":"a cat","steps":"many"}""", null)]
    [InlineData("""{"prompt":"a cat","steps":0}""", null)]
    [InlineData("""{"prompt":"a cat","strength":0}""", null)]
    [InlineData("""{"prompt":"a cat","strength":1.5}""", null)]
    [InlineData("""{"prompt":"a cat","flowShift":-1}""", null)]
    [InlineData("""{"prompt":"a cat","flowShift":"six"}""", null)]
    [InlineData("""{"prompt":"a cat"}""", """{"flowShift":101}""")]
    [InlineData("""{"prompt":"a cat"}""", """{"prompt":"a dog"}""")]
    [InlineData("""{"prompt":"a cat"}""", """{"height":512}""")]
    [InlineData("""["a cat"]""", null)]
    public void An_input_the_plugin_cant_read_fails_as_invalid_input(string input, string? defaults)
    {
        var failure = Assert.Throws<PluginException>(() => ImageRequest.Parse(JsonNode.Parse(input), defaults is null ? null : JsonNode.Parse(defaults)));

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
        Assert.False(failure.Retryable);
    }

    [Fact]
    public void A_size_given_is_kept()
    {
        var request = ImageRequest.Parse(new JsonObject { ["prompt"] = "a cat", ["width"] = 640, ["height"] = 384 }, null);

        Assert.Equal((640, 384), request.Size(new Picture(100, 100, 3, new byte[100 * 100 * 3])));
    }

    [Theory]
    [InlineData(1600, 900)]
    [InlineData(300, 1200)]
    [InlineData(1024, 1024)]
    public void Without_a_size_the_input_images_shape_is_kept_at_about_the_area_asked_in_multiples_of_32(int width, int height)
    {
        var megapixels = 0.5;
        var request = ImageRequest.Parse(new JsonObject { ["prompt"] = "a cat", ["megapixels"] = megapixels }, null);

        var (madeWidth, madeHeight) = request.Size(new Picture(width, height, 3, []));

        Assert.Equal(0, madeWidth % 32);
        Assert.Equal(0, madeHeight % 32);
        Assert.InRange((double)madeWidth / madeHeight, (double)width / height * 0.9, (double)width / height * 1.1);
        Assert.InRange(madeWidth * madeHeight / 1e6, megapixels * 0.85, megapixels * 1.15);
    }

    [Fact]
    public void Without_a_size_or_an_image_it_is_a_square_of_the_default_area()
    {
        var (width, height) = ImageRequest.Parse(new JsonObject { ["prompt"] = "a cat" }, null).Size(null);

        Assert.Equal(width, height);
        Assert.InRange(width * height / 1e6, ImageRequest.DefaultMegapixels * 0.9, ImageRequest.DefaultMegapixels * 1.1);
    }

    [Fact]
    public void The_vae_works_in_tiles_above_the_size_that_needs_it_unless_told()
    {
        Pass PassOf(int side, bool? tiling) => ImageRequest.Parse(new JsonObject { ["prompt"] = "a cat", ["width"] = side, ["height"] = side, ["vaeTiling"] = tiling }, null).Pass([], [], 1);
        var small = (int)Math.Sqrt(ImageRequest.TiledAbovePixels) / 32 * 32;
        var big = small + 64;

        Assert.False(PassOf(small, null).VaeTiling);
        Assert.True(PassOf(big, null).VaeTiling);
        Assert.False(PassOf(big, false).VaeTiling);
        Assert.True(PassOf(small, true).VaeTiling);
    }

    [Fact]
    public void A_pass_records_every_setting_and_the_seed_to_make_it_again()
    {
        var pass = ImageRequest.Parse(new JsonObject { ["prompt"] = "a cat", ["steps"] = 6, ["strength"] = 0.4 }, null).Pass([], [], 1234);

        var parameters = pass.Parameters();

        Assert.Equal(pass.Prompt, parameters["prompt"]!.GetValue<string>());
        Assert.Equal(pass.Seed, parameters["seed"]!.GetValue<long>());
        Assert.Equal(pass.Steps, parameters["steps"]!.GetValue<int>());
        Assert.Equal(pass.Strength, parameters["strength"]!.GetValue<double>());
        Assert.Equal((pass.Width, pass.Height), (parameters["width"]!.GetValue<int>(), parameters["height"]!.GetValue<int>()));
    }

    [Fact]
    public void A_flow_shift_comes_from_the_input_or_else_the_models_defaults_and_is_recorded_with_the_pass()
    {
        var defaults = new JsonObject { ["flowShift"] = 6 };

        var fromDefaults = ImageRequest.Parse(new JsonObject { ["prompt"] = "a cat" }, defaults).Pass([], [], 1);
        var fromInput = ImageRequest.Parse(new JsonObject { ["prompt"] = "a cat", ["flowShift"] = 3.5 }, defaults).Pass([], [], 1);
        var fromNeither = ImageRequest.Parse(new JsonObject { ["prompt"] = "a cat" }, null).Pass([], [], 1);

        Assert.Equal(6, fromDefaults.FlowShift);
        Assert.Equal(3.5, fromInput.FlowShift);
        Assert.Null(fromNeither.FlowShift);
        Assert.Equal(fromInput.FlowShift, fromInput.Parameters()["flowShift"]!.GetValue<double>());
    }

    [Fact]
    public void Loras_are_read_in_order_each_by_its_files_hash_and_as_trained_when_no_strength_is_given()
    {
        var (style, detail, strength) = (new string('a', 64), new string('b', 64), -0.75);

        var request = ImageRequest.Parse(JsonNode.Parse($$"""{"prompt":"a cat","loras":[{"file":"{{style}}","strength":{{strength.ToString(CultureInfo.InvariantCulture)}}},{"file":"{{detail}}"}]}"""), null);

        Assert.Equal([new Lora(style, strength), new Lora(detail, Lora.AsTrained)], request.Loras);
        Assert.Empty(ImageRequest.Parse(new JsonObject { ["prompt"] = "a cat" }, null).Loras);
    }

    [Theory]
    [InlineData("""{"prompt":"a cat","loras":{"file":"x"}}""", null)]
    [InlineData("""{"prompt":"a cat","loras":["x"]}""", null)]
    [InlineData("""{"prompt":"a cat","loras":[{"strength":1}]}""", null)]
    [InlineData("""{"prompt":"a cat","loras":[{"file":7}]}""", null)]
    [InlineData("""{"prompt":"a cat","loras":[{"file":"x","strength":2.5}]}""", null)]
    [InlineData("""{"prompt":"a cat","loras":[{"file":"x","strength":-3}]}""", null)]
    [InlineData("""{"prompt":"a cat","loras":[{"file":"x","strength":"strong"}]}""", null)]
    [InlineData("""{"prompt":"a cat","loras":[{"file":"x","weight":1}]}""", null)]
    [InlineData("""{"prompt":"a cat","loras":[{"file":"x"},{"file":"x","strength":0.5}]}""", null)]
    [InlineData("""{"prompt":"a cat"}""", """{"loras":[{"file":"x"}]}""")]
    public void Loras_the_plugin_cant_read_fail_as_invalid_input(string input, string? defaults)
    {
        var failure = Assert.Throws<PluginException>(() => ImageRequest.Parse(JsonNode.Parse(input), defaults is null ? null : JsonNode.Parse(defaults)));

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
        Assert.False(failure.Retryable);
    }

    [Theory]
    [InlineData(Lora.MinStrength)]
    [InlineData(Lora.MaxStrength)]
    [InlineData(0)]
    public void A_strength_within_the_range_is_kept(double strength)
    {
        var request = ImageRequest.Parse(new JsonObject { ["prompt"] = "a cat", ["loras"] = new JsonArray(new JsonObject { ["file"] = "x", ["strength"] = strength }) }, null);

        Assert.Equal(strength, Assert.Single(request.Loras).Strength);
    }

    [Fact]
    public void A_pass_records_each_lora_by_its_files_hash_with_its_strength()
    {
        var loras = new[] { new Lora(new string('a', 64), 0.8), new Lora(new string('b', 64), -1) };
        var pass = ImageRequest.Parse(new JsonObject { ["prompt"] = "a cat" }, null).Pass([], [.. loras.Select(lora => new LoraFile(lora, new FileInfo(lora.Sha256)))], 1);

        var recorded = pass.Parameters()["loras"]!.AsArray();

        Assert.Equal(loras, recorded.Select(lora => new Lora(lora!["file"]!.GetValue<string>(), lora["strength"]!.GetValue<double>())));
        Assert.Empty(ImageRequest.Parse(new JsonObject { ["prompt"] = "a cat" }, null).Pass([], [], 1).Parameters()["loras"]!.AsArray());
    }

    [Fact]
    public void The_models_settings_for_its_context_come_from_its_defaults_beside_those_for_its_images()
    {
        var settings = ModelSettings.From(new JsonObject { ["rng"] = "cpu", ["flashAttention"] = true, ["alpha"] = true, ["steps"] = 4 });

        Assert.Equal(new ModelSettings("cpu", true, true), settings);
        Assert.Equal(new ModelSettings(null, null, false), ModelSettings.From(null));
        Assert.Throws<PluginException>(() => ModelSettings.From(new JsonObject { ["colour"] = "red" }));
    }
}

public sealed class ImageFilesTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-images-");

    public void Dispose() => folder.Delete(recursive: true);

    private static Picture Noise(int width, int height, int channels, int seed)
    {
        var pixels = new byte[width * height * channels];
        var random = new Random(seed);
        // Half noise, half smooth, so that every filter wins somewhere.
        for (var index = 0; index < pixels.Length; index++) pixels[index] = index % (width * channels) < width * channels / 2 ? (byte)random.Next(256) : (byte)(index / channels % 7 * 30);
        return new Picture(width, height, channels, pixels);
    }

    private FileInfo Save(byte[] bytes, string name = "image.png")
    {
        var file = new FileInfo(Path.Combine(folder.FullName, name));
        File.WriteAllBytes(file.FullName, bytes);
        return file;
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void A_png_holds_the_pixels_exactly_as_given(int channels)
    {
        var image = Noise(37, 23, channels, seed: channels);

        var decoded = ImageResult.FromMemory(ImageFiles.Png(image, []), channels == 4 ? ColorComponents.RedGreenBlueAlpha : ColorComponents.RedGreenBlue);

        Assert.Equal((image.Width, image.Height), (decoded.Width, decoded.Height));
        Assert.Equal(image.Pixels, decoded.Data);
    }

    [Fact]
    public void The_engines_metadata_goes_right_after_the_header_and_every_chunk_checks()
    {
        var metadata = Chunk("tEXt", Encoding.Latin1.GetBytes("parameters\0a cat, seed 42"));

        var png = ImageFiles.Png(Noise(8, 8, 3, seed: 1), metadata);

        var chunks = Chunks(png);
        Assert.Equal("IHDR", chunks[0].Type);
        Assert.Equal("tEXt", chunks[1].Type);
        Assert.Equal("IEND", chunks[^1].Type);
        Assert.All(chunks, chunk => Assert.True(chunk.Valid, $"{chunk.Type}'s CRC doesn't match"));
        Assert.Equal(metadata, png.AsSpan(8 + 12 + 13, metadata.Length).ToArray());
    }

    [Fact]
    public void A_text_chunk_is_an_itxt_of_its_keyword_and_utf8_text_and_its_crc_checks()
    {
        const string keyword = "parameters", text = "a cat on a mat, zażółć\nSteps: 20";

        var chunk = ImageFiles.TextChunk(keyword, text);

        Assert.Equal(Chunk("iTXt", [.. Encoding.Latin1.GetBytes(keyword), 0, 0, 0, 0, 0, .. Encoding.UTF8.GetBytes(text)]), chunk);
        Assert.All(Chunks(ImageFiles.Png(Noise(8, 8, 3, seed: 1), chunk)), each => Assert.True(each.Valid, $"{each.Type}'s CRC doesn't match"));
    }

    [Theory]
    [InlineData("""{"prompt":"a cat","infotext":"a cat\nSteps: 20, Seed: 42"}""", "a cat\nSteps: 20, Seed: 42")]
    [InlineData("{}", null)]
    [InlineData("""{"infotext":7}""", null)]
    [InlineData("not json", null)]
    [InlineData(null, null)]
    public void The_settings_text_is_the_engines_infotext_or_none(string? metadata, string? infotext) => Assert.Equal(infotext, EngineContext.Infotext(metadata));

    [Fact]
    public void Transparent_parts_go_on_white_unless_the_model_takes_transparency()
    {
        // Opaque red, then fully transparent black.
        var image = new Picture(2, 1, 4, [255, 0, 0, 255, 0, 0, 0, 0]);
        var file = Save(ImageFiles.Png(image, []));

        var flat = ImageFiles.Read(file, keepAlpha: false);
        var kept = ImageFiles.Read(file, keepAlpha: true);

        Assert.Equal(3, flat.Channels);
        Assert.Equal(new byte[] { 255, 0, 0, 255, 255, 255 }, flat.Pixels);
        Assert.Equal(image, kept with { Pixels = image.Pixels });
        Assert.Equal(image.Pixels, kept.Pixels);
    }

    [Fact]
    public void An_opaque_image_is_read_as_rgb_even_for_a_model_that_takes_transparency()
    {
        var image = Noise(5, 4, 3, seed: 2);

        var read = ImageFiles.Read(Save(ImageFiles.Png(image, [])), keepAlpha: true);

        Assert.Equal(3, read.Channels);
        Assert.Equal(image.Pixels, read.Pixels);
    }

    [Fact]
    public void A_file_that_isnt_an_image_fails_as_invalid_input()
    {
        var failure = Assert.Throws<PluginException>(() => ImageFiles.Read(Save(Encoding.UTF8.GetBytes("not an image"), "notes.txt"), keepAlpha: false));

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
    }

    private sealed record PngChunk(string Type, bool Valid);

    private static List<PngChunk> Chunks(byte[] png)
    {
        var chunks = new List<PngChunk>();
        for (var at = 8; at < png.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            var typeAndData = png.AsSpan(at + 4, 4 + length);
            var crc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at + 8 + length));
            chunks.Add(new PngChunk(Encoding.ASCII.GetString(typeAndData[..4]), Crc32(typeAndData) == crc));
            at += 12 + length;
        }
        return chunks;
    }

    private static byte[] Chunk(string type, byte[] data)
    {
        var chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(chunk, 4);
        data.CopyTo(chunk, 8);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), Crc32(chunk.AsSpan(4, 4 + data.Length)));
        return chunk;
    }

    // CRC-32 as PNG defines it, bit by bit.
    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ (0xEDB88320 & (uint)-(int)(crc & 1));
        }
        return ~crc;
    }
}

/// <summary>A context of the engine's in the test's hands: it makes images with a function, and says what was done to it.</summary>
internal sealed class FakeContext(Func<Pass, Action<EngineProgress>, CancellationToken, GeneratedImage> generate, bool makesImages = true) : IEngineContext
{
    public ManualResetEventSlim Cancelled { get; } = new();
    public bool Disposed { get; private set; }

    public bool MakesImages() => makesImages;

    public string? ModelName() => null;

    public GeneratedImage Generate(Pass pass, Action<EngineProgress> progress, CancellationToken cancellation) => generate(pass, progress, cancellation);

    public void Cancel() => Cancelled.Set();

    public void Dispose() => Disposed = true;

    public static GeneratedImage Blank(Pass pass) => new(new Picture(pass.Width, pass.Height, 3, new byte[pass.Width * pass.Height * 3]), []);
}

public sealed class EngineSessionTests
{
    private static readonly Pass AnyPass = ImageRequest.Parse(new JsonObject { ["prompt"] = "a cat", ["width"] = 64, ["height"] = 64 }, null).Pass([], [], 1);
    private static readonly GenerationException ShortOfGpuMemory = new(Status.GenerationFailed, "diffusion model segment 25/34 (blocks 24-24) failed during weight preparation");
    private static readonly GenerationException OutOfRam = new(Status.OutOfMemory, "RAM graph capacity exceeded");

    /// <summary>A session whose contexts fail with <paramref name="failures"/>, one per image, in turn (null: the image is made); and the contexts it made, each with whether it reads the model from disk.</summary>
    private static (EngineSession Session, List<(bool FromDisk, FakeContext Context)> Made) Session(params GenerationException?[] failures)
    {
        var next = new Queue<GenerationException?>(failures);
        var made = new List<(bool, FakeContext)>();
        var session = new EngineSession(fromDisk =>
        {
            var context = new FakeContext((pass, _, _) => next.Count > 0 && next.Dequeue() is { } failure ? throw failure : FakeContext.Blank(pass));
            made.Add((fromDisk, context));
            return context;
        }, (_, _) => { });
        return (session, made);
    }

    [Fact]
    public void When_the_gpu_cant_make_room_the_image_is_made_again_by_a_fresh_context()
    {
        var (session, made) = Session(ShortOfGpuMemory, null);

        session.Generate(AnyPass, _ => { }, CancellationToken.None);

        Assert.Equal(2, made.Count);
        Assert.True(made[0].Context.Disposed);
        Assert.False(made[1].Context.Disposed);
        Assert.False(made[1].FromDisk);
        Assert.False(session.FromDisk);
    }

    [Fact]
    public void When_ram_runs_out_the_model_is_read_from_disk_from_then_on()
    {
        var (session, made) = Session(OutOfRam, null, ShortOfGpuMemory, null);

        session.Generate(AnyPass, _ => { }, CancellationToken.None);
        session.Generate(AnyPass, _ => { }, CancellationToken.None);

        Assert.True(session.FromDisk);
        Assert.Equal([false, true, true], made.Select(context => context.FromDisk));
        Assert.Equal([true, true, false], made.Select(context => context.Context.Disposed));
    }

    [Fact]
    public void Read_from_disk_already_running_out_of_memory_fails_the_image()
    {
        var (session, made) = Session(OutOfRam, OutOfRam);

        var failure = Assert.Throws<GenerationException>(() => session.Generate(AnyPass, _ => { }, CancellationToken.None));

        Assert.Same(OutOfRam, failure);
        Assert.Equal(2, made.Count);
    }

    [Fact]
    public void A_cancelled_image_is_never_made_again()
    {
        var (session, made) = Session(OutOfRam);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<GenerationException>(() => session.Generate(AnyPass, _ => { }, cancelled.Token));

        Assert.Single(made);
        Assert.False(session.FromDisk);
    }

    [Fact]
    public void Another_failure_isnt_tried_again()
    {
        var other = new GenerationException(Status.InvalidArgument, "unknown sampler");
        var (session, made) = Session(other);

        Assert.Same(other, Assert.Throws<GenerationException>(() => session.Generate(AnyPass, _ => { }, CancellationToken.None)));
        Assert.Single(made);
    }
}

public sealed class DiskReadsTests
{
    private static EngineProgress Step(long step, long total = 20) => new("sampling", "", step, total);

    /// <summary>Runs steps 1 to <paramref name="steps"/>, with the model read during those in <paramref name="readIn"/>; what the reads said at each step.</summary>
    private static List<bool> Run(DiskReads reads, int steps, Func<int, bool> readIn) => Enumerable.Range(1, steps).Select(step =>
    {
        if (readIn(step)) reads.Read();
        return reads.At(Step(step));
    }).ToList();

    [Fact]
    public void A_model_read_only_in_the_first_steps_is_kept_in_memory()
    {
        var said = Run(new DiskReads(), 10, step => step <= DiskReads.FirstSteps);

        Assert.DoesNotContain(true, said);
    }

    [Fact]
    public void A_model_read_in_steps_running_after_the_first_is_read_from_disk()
    {
        var said = Run(new DiskReads(), 10, _ => true);

        Assert.Equal(DiskReads.FirstSteps + DiskReads.InARow, said.IndexOf(true) + 1);
        Assert.All(said.Skip(DiskReads.FirstSteps + DiskReads.InARow), Assert.True);
    }

    [Fact]
    public void A_read_now_and_then_isnt_enough()
    {
        var said = Run(new DiskReads(), 12, step => step % (DiskReads.InARow + 1) == 0);

        Assert.DoesNotContain(true, said);
    }

    [Fact]
    public void Another_image_is_judged_afresh()
    {
        var reads = new DiskReads();
        Run(reads, 10, _ => true);

        var said = Run(reads, 10, step => step <= DiskReads.FirstSteps);

        Assert.DoesNotContain(true, said);
        Assert.False(reads.FromDisk);
    }

    [Fact]
    public void A_line_of_the_engines_log_tells_a_read()
    {
        Assert.True(DiskReads.IsRead("loading 16/521 tensors from model.safetensors"));
        Assert.False(DiskReads.IsRead("sampling completed, taking 3.2s"));
    }
}

public sealed class StableDiffusionCppPluginTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-sd-plugin-");

    public void Dispose() => folder.Delete(recursive: true);

    private sealed class Context(DirectoryInfo work, CancellationToken cancellation) : IJobContext
    {
        public List<Progress> Reported { get; } = [];
        public CancellationToken Cancellation => cancellation;
        public DirectoryInfo WorkDirectory => work;
        public void Report(Progress progress) => Reported.Add(progress);
    }

    private ModelFiles Model(JsonNode? defaults = null, params string[] roles) => new("my-image-model", 1, roles.Select(role => new ModelFile(role, new FileInfo(Path.Combine(folder.FullName, role + ".safetensors")), new string('a', 64))).ToList(), defaults);

    private FileInfo InputImage(int width, int height)
    {
        var file = new FileInfo(Path.Combine(folder.FullName, $"input-{width}x{height}.png"));
        File.WriteAllBytes(file.FullName, ImageFiles.Png(new Picture(width, height, 3, new byte[width * height * 3]), []));
        return file;
    }

    private Context NewContext(CancellationToken cancellation = default) => new(folder.CreateSubdirectory("work-" + Guid.NewGuid().ToString("N")), cancellation);

    /// <summary>A job's input file as the peon's cache keeps it: named by its sha256.</summary>
    private FileInfo Cached(byte[] bytes)
    {
        var file = new FileInfo(Path.Combine(folder.FullName, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        File.WriteAllBytes(file.FullName, bytes);
        return file;
    }

    private FileInfo CachedImage(int width, int height) => Cached(ImageFiles.Png(new Picture(width, height, 3, new byte[width * height * 3]), []));

    private FileInfo CachedLora(string name) => Cached(Encoding.UTF8.GetBytes($"the weights of {name}"));

    private static JsonObject WithLoras(string prompt, params (FileInfo File, double Strength)[] loras) => new()
    {
        ["prompt"] = prompt,
        ["width"] = 64,
        ["height"] = 64,
        ["loras"] = new JsonArray([.. loras.Select(lora => (JsonNode?)new JsonObject { ["file"] = lora.File.Name, ["strength"] = lora.Strength })]),
    };

    [Fact]
    public void A_todos_input_file_is_found_by_its_hash()
    {
        var (image, lora) = (CachedImage(8, 8), CachedLora("a style"));
        var todo = new Todo(1, null, [image, lora]);

        Assert.Same(lora, todo.FileWithHash(lora.Name));
        Assert.Same(image, todo.FileWithHash(image.Name));
        Assert.Null(todo.FileWithHash(new string('0', 64)));
    }

    [Fact]
    public async Task An_edits_loras_go_to_the_engine_by_their_files_and_its_other_files_are_its_images_whatever_their_order()
    {
        var passes = new List<Pass>();
        var plugin = new StableDiffusionCppPlugin((_, _) => new FakeContext((pass, _, _) =>
        {
            passes.Add(pass);
            return FakeContext.Blank(pass);
        }));
        var model = Model(null, "model");
        await plugin.LoadAsync(model, CancellationToken.None);
        var (style, image, reference, detail) = (CachedLora("a style"), CachedImage(96, 64), CachedImage(32, 32), CachedLora("more detail"));

        var result = await plugin.RunAsync(OneTodo.Job("job-1", StableDiffusionCppPlugin.Edit, WithLoras("turn it into a watercolour", (detail, 0.5), (style, -1.25)), [style, image, reference, detail], model, 1, null), NewContext()).OnlyAsync();

        var pass = Assert.Single(passes);
        Assert.Equal([(detail, 0.5), (style, -1.25)], pass.Loras.Select(lora => (lora.File, lora.Lora.Strength)));
        Assert.Equal([(96, 64), (32, 32)], pass.Images.Select(picture => (picture.Width, picture.Height)));
        Assert.Equal([new Lora(detail.Name, 0.5), new Lora(style.Name, -1.25)], result.Parameters!["loras"]!.AsArray().Select(lora => new Lora(lora!["file"]!.GetValue<string>(), lora["strength"]!.GetValue<double>())));
    }

    [Fact]
    public async Task A_jobs_loras_apply_to_its_image_alone_and_the_next_job_runs_on_the_same_model_without_them()
    {
        var contexts = 0;
        var passes = new List<Pass>();
        var plugin = new StableDiffusionCppPlugin((_, _) =>
        {
            contexts++;
            return new FakeContext((pass, _, _) =>
            {
                passes.Add(pass);
                return FakeContext.Blank(pass);
            });
        });
        var model = Model(null, "model");
        await plugin.LoadAsync(model, CancellationToken.None);
        var lora = CachedLora("a style");

        await plugin.RunAsync(OneTodo.Job("job-1", StableDiffusionCppPlugin.Generate, WithLoras("a cat", (lora, 1)), [lora], model, 1, null), NewContext()).OnlyAsync();
        var after = await plugin.RunAsync(OneTodo.Job("job-2", StableDiffusionCppPlugin.Generate, WithLoras("a cat"), [], model, 1, null), NewContext()).OnlyAsync();

        Assert.Equal(1, contexts);
        Assert.Equal([1, 0], passes.Select(pass => pass.Loras.Count));
        Assert.Empty(after.Parameters!["loras"]!.AsArray());
    }

    [Fact]
    public async Task A_lora_the_job_hasnt_sent_fails_it_for_good_as_invalid_input()
    {
        var plugin = new StableDiffusionCppPlugin((_, _) => new FakeContext((pass, _, _) => FakeContext.Blank(pass)));
        var model = Model(null, "model");
        await plugin.LoadAsync(model, CancellationToken.None);
        var (sent, notSent) = (CachedLora("a style"), CachedLora("another style"));

        var failure = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(OneTodo.Job("job-1", StableDiffusionCppPlugin.Generate, WithLoras("a cat", (notSent, 1)), [sent], model, 1, null), NewContext()).OnlyAsync());

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
        Assert.False(failure.Retryable);
    }

    [Fact]
    public async Task An_edit_whose_only_file_is_a_lora_has_no_image_to_edit()
    {
        var plugin = new StableDiffusionCppPlugin((_, _) => new FakeContext((pass, _, _) => FakeContext.Blank(pass)));
        var model = Model(null, "model");
        await plugin.LoadAsync(model, CancellationToken.None);
        var lora = CachedLora("a style");

        var failure = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(OneTodo.Job("job-1", StableDiffusionCppPlugin.Edit, WithLoras("a cat", (lora, 1)), [lora], model, 1, null), NewContext()).OnlyAsync());

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
    }

    [Fact]
    public void The_plugin_runs_both_kinds_of_image_jobs_and_names_each_role_once()
    {
        var plugin = new StableDiffusionCppPlugin();

        Assert.Equal([StableDiffusionCppPlugin.Generate, StableDiffusionCppPlugin.Edit], plugin.Kinds);
        Assert.Equal(plugin.Roles.Count, plugin.Roles.Select(role => role.Role).Distinct().Count());
        Assert.Equal(StableDiffusionCppPlugin.ModelRoles.Count, StableDiffusionCppPlugin.ModelRoles.Select(role => role.Key).Distinct().Count());
        Assert.All(plugin.Roles, role => Assert.NotEmpty(role.Patterns));
    }

    [Fact]
    public void A_models_files_go_to_the_engine_under_their_roles_keys()
    {
        var model = Model(null, "diffusion", "vae", "text-encoder");

        var files = StableDiffusionCppPlugin.FilesOf(model);

        Assert.Equal(model.Files.Select(file => file.Path.FullName), files.Select(file => file.Path));
        Assert.Equal(model.Files.Select(file => StableDiffusionCppPlugin.ModelRoles.Single(known => known.Role.Role == file.Role).Key), files.Select(file => file.Key));
    }

    [Fact]
    public void A_tokenizer_goes_to_the_engine_as_the_main_text_encoders_even_from_a_path_with_an_equals_sign()
    {
        Assert.Equal("tokenizer.json", StableDiffusionCppPlugin.MainTokenizer("tokenizer.json"));
        Assert.Equal("main=/models/a=b/tokenizer.json", StableDiffusionCppPlugin.MainTokenizer("/models/a=b/tokenizer.json"));
    }

    [Theory]
    [InlineData("Ming-Image-0.2-Design-Q8_0.gguf", "diffusion")]
    [InlineData("Ming-Image-0.2-Design-TE-Q4_K_M.gguf", "text-encoder")]
    [InlineData("tokenizer.json", "tokenizer")]
    [InlineData("mllm/tokenizer.json", "tokenizer")]
    [InlineData("vae/ming_image_vae_bf16.safetensors", "vae")]
    [InlineData("split_files/diffusion_models/ming_image_0.1_design_bf16.safetensors", "diffusion")]
    [InlineData("split_files/text_encoders/ming_image_0.1_ling_mini_2.0_bf16.safetensors", "text-encoder")]
    [InlineData("tokenizer_config.json", null)]
    public void Ming_images_files_are_guessed_to_play_their_roles(string path, string? role)
    {
        var guessed = new StableDiffusionCppPlugin().Roles.FirstOrDefault(known => known.Patterns.Any(pattern => Matches(pattern, path)));

        Assert.Equal(role, guessed?.Role);
    }

    /// <summary>Whether a role's pattern recognises a file, as the dashboard matches them: * for any run of characters, case ignored; a pattern without a / against the file's name, one with a / against its path.</summary>
    private static bool Matches(string pattern, string path) => System.Text.RegularExpressions.Regex.IsMatch(pattern.Contains('/') ? path : Path.GetFileName(path), "^" + string.Join(".*", pattern.Split('*').Select(System.Text.RegularExpressions.Regex.Escape)) + "$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    [Fact]
    public void A_model_with_nothing_to_make_images_with_or_a_role_unknown_doesnt_load()
    {
        Assert.Throws<PluginException>(() => StableDiffusionCppPlugin.FilesOf(Model(null, "vae", "text-encoder")));
        Assert.Throws<PluginException>(() => StableDiffusionCppPlugin.FilesOf(Model(null, "model", "upscaler")));
    }

    [Fact]
    public async Task A_model_the_engine_makes_no_images_with_isnt_kept()
    {
        var contexts = new List<FakeContext>();
        var plugin = new StableDiffusionCppPlugin((_, _) =>
        {
            contexts.Add(new FakeContext((pass, _, _) => FakeContext.Blank(pass), makesImages: false));
            return contexts[^1];
        });

        await Assert.ThrowsAsync<PluginException>(() => plugin.LoadAsync(Model(null, "model"), CancellationToken.None));

        Assert.True(Assert.Single(contexts).Disposed);
    }

    [Fact]
    public async Task An_edit_hands_the_image_to_the_engine_and_back_a_png_of_what_it_made_with_its_progress()
    {
        Pass? asked = null;
        ContextOptions? loadedWith = null;
        var plugin = new StableDiffusionCppPlugin((options, _) =>
        {
            loadedWith = options;
            return new FakeContext((pass, progress, _) =>
            {
                asked = pass;
                for (var step = 1; step <= pass.Steps; step++) progress(new EngineProgress("sampling", "", step, pass.Steps.Value));
                return FakeContext.Blank(pass);
            });
        });
        var (steps, seed) = (3, 42L);
        var model = Model(new JsonObject { ["steps"] = steps, ["alpha"] = true }, "diffusion", "vae");
        await plugin.LoadAsync(model, CancellationToken.None);
        var context = NewContext();
        var input = InputImage(96, 64);

        var result = await plugin.RunAsync(OneTodo.Job("job-1", StableDiffusionCppPlugin.Edit, new JsonObject { ["prompt"] = "turn it into a watercolour", ["seed"] = seed }, [input], model, 1, null), context).OnlyAsync();

        Assert.NotNull(asked);
        Assert.True(loadedWith!.Settings.Alpha);
        Assert.Equal(steps, asked.Steps);
        Assert.Equal(seed, asked.Seed);
        Assert.Equal((96, 64), (Assert.Single(asked.Images).Width, asked.Images[0].Height));
        Assert.Equal(seed, result.Seed);
        Assert.Equal(seed, result.Parameters!["seed"]!.GetValue<long>());
        var made = ImageResult.FromMemory(File.ReadAllBytes(Assert.Single(result.Files).FullName));
        Assert.Equal((asked.Width, asked.Height), (made.Width, made.Height));
        Assert.Equal((asked.Width, asked.Height), (result.Output!["width"]!.GetValue<int>(), result.Output["height"]!.GetValue<int>()));
        Assert.Equal(Enumerable.Range(1, steps).Select(step => ((int?)step, (int?)steps)), context.Reported.Select(progress => (progress.Step, progress.Steps)));
    }

    [Fact]
    public async Task An_edit_without_an_image_fails_as_invalid_input()
    {
        var plugin = new StableDiffusionCppPlugin((_, _) => new FakeContext((pass, _, _) => FakeContext.Blank(pass)));
        var model = Model(null, "model");
        await plugin.LoadAsync(model, CancellationToken.None);

        var failure = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(OneTodo.Job("job-1", StableDiffusionCppPlugin.Edit, new JsonObject { ["prompt"] = "a cat" }, [], model, 1, null), NewContext()).OnlyAsync());

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
    }

    [Fact]
    public async Task A_seed_not_given_is_chosen_and_recorded()
    {
        var plugin = new StableDiffusionCppPlugin((_, _) => new FakeContext((pass, _, _) => FakeContext.Blank(pass)));
        var model = Model(null, "model");
        await plugin.LoadAsync(model, CancellationToken.None);

        var result = await plugin.RunAsync(OneTodo.Job("job-1", StableDiffusionCppPlugin.Generate, new JsonObject { ["prompt"] = "a cat", ["width"] = 64, ["height"] = 64 }, [], model, 1, null), NewContext()).OnlyAsync();

        Assert.NotNull(result.Seed);
        Assert.Equal(result.Seed, result.Parameters!["seed"]!.GetValue<long>());
    }

    [Fact]
    public async Task Cancelling_the_job_stops_the_engine_mid_image()
    {
        using var entered = new ManualResetEventSlim();
        FakeContext? made = null;
        var plugin = new StableDiffusionCppPlugin((_, _) => made = new FakeContext((_, _, _) =>
        {
            entered.Set();
            return made!.Cancelled.Wait(TimeSpan.FromSeconds(10)) ? throw new GenerationException(Status.Cancelled, "cancelled") : throw new TimeoutException("never cancelled");
        }));
        var model = Model(null, "model");
        await plugin.LoadAsync(model, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        var running = plugin.RunAsync(OneTodo.Job("job-1", StableDiffusionCppPlugin.Generate, new JsonObject { ["prompt"] = "a cat", ["width"] = 64, ["height"] = 64 }, [], model, 1, null), NewContext(cancellation.Token)).OnlyAsync();
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.True(made!.Cancelled.IsSet);
    }

    [Fact]
    public async Task Running_out_of_memory_is_worth_another_peons_try_and_a_bad_setting_isnt()
    {
        var failures = new Queue<GenerationException>([new(Status.OutOfMemory, "out of memory"), new(Status.OutOfMemory, "out of memory"), new(Status.InvalidArgument, "unknown sampler")]);
        var plugin = new StableDiffusionCppPlugin((_, _) => new FakeContext((_, _, _) => throw failures.Dequeue()));
        var model = Model(null, "model");
        await plugin.LoadAsync(model, CancellationToken.None);
        Job Job() => OneTodo.Job("job-1", StableDiffusionCppPlugin.Generate, new JsonObject { ["prompt"] = "a cat", ["width"] = 64, ["height"] = 64 }, [], model, 1, null);

        var memory = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(Job(), NewContext()).OnlyAsync());
        var setting = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(Job(), NewContext()).OnlyAsync());

        Assert.True(memory.Retryable);
        Assert.False(setting.Retryable);
        Assert.Equal(Fields.Invalid("").Code, setting.Code);
    }

    [Fact]
    public void Progress_says_why_an_image_is_slow_when_the_model_is_read_from_disk()
    {
        var sampling = new EngineProgress("sampling", "", 5, 20);

        Assert.Equal(((int?)5, (int?)20), (StableDiffusionCppPlugin.Reported(sampling, false).Step, StableDiffusionCppPlugin.Reported(sampling, false).Steps));
        Assert.Null(StableDiffusionCppPlugin.Reported(sampling, false).Message);
        Assert.Equal(DiskReads.Words(false), StableDiffusionCppPlugin.Reported(sampling with { FromDisk = true }, false).Message);
        Assert.Equal(DiskReads.Words(true), StableDiffusionCppPlugin.Reported(sampling with { FromDisk = true }, true).Message);
        Assert.Null(StableDiffusionCppPlugin.Reported(new EngineProgress("loading", "", 0, 0), false).Steps);
    }
}
