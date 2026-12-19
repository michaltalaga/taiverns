using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Taiverns.Client;
using Taiverns.Worker.Plugins;
using Taiverns.Worker.Plugins.Onnx;

namespace Taiverns.Worker.Tests;

public sealed class DetectSettingsTests
{
    [Fact]
    public void Without_settings_the_network_is_read_as_the_first_layout_with_the_plugins_own_settings()
    {
        var settings = DetectSettings.Parse(null, null);

        Assert.Same(DetectSettings.Layouts[0], settings.Decoder.Layout);
        Assert.Null(settings.Size);
        Assert.Equal(Letterbox.Centre, settings.Letterbox);
        Assert.Equal(DetectSettings.YoloGrey, settings.Fill);
        Assert.Equal([0.0, 0, 0], settings.Mean);
        Assert.Equal([1.0, 1, 1], settings.Deviation);
        Assert.False(settings.Bgr);
        Assert.Equal(DetectSettings.DefaultScore, settings.Score);
        Assert.Equal(DetectSettings.DefaultIou, settings.Iou);
        Assert.Equal(DetectSettings.DefaultLimit, settings.Limit);
        Assert.Null(settings.Names);
        Assert.Equal(0, Assert.IsType<AnchorFree.Decoder>(settings.Decoder).Keypoints);
    }

    [Fact]
    public void The_input_wins_setting_by_setting_over_the_models_defaults_the_layouts_own_among_them()
    {
        var defaults = new JsonObject { ["layout"] = "anchorBased", ["strides"] = new JsonArray(8, 16), ["anchors"] = 1, ["score"] = 0.5, ["names"] = new JsonArray("face"), ["channels"] = "bgr" };

        var settings = DetectSettings.Parse(new JsonObject { ["anchors"] = 3, ["score"] = 0.7, ["letterbox"] = "topLeft" }, defaults);

        var decoder = Assert.IsType<AnchorBased.Decoder>(settings.Decoder);
        Assert.Equal([8, 16], decoder.Strides);
        Assert.Equal(3, decoder.Anchors);
        Assert.Equal(0.7, settings.Score);
        Assert.Equal(Letterbox.TopLeft, settings.Letterbox);
        Assert.Equal(["face"], settings.Names!);
        Assert.True(settings.Bgr);
    }

    [Theory]
    [InlineData("anchorFree")]
    [InlineData("anchorBased")]
    public void The_record_runs_the_todo_again_as_it_ran(string layout)
    {
        var input = new JsonObject { ["layout"] = layout, ["size"] = 320, ["letterbox"] = "topLeft", ["fill"] = new JsonArray(1, 2, 3), ["mean"] = new JsonArray(0.5, 0.5, 0.5), ["deviation"] = new JsonArray(0.25, 0.5, 0.75), ["channels"] = "bgr", ["score"] = 0.3, ["iou"] = 0.6, ["limit"] = 7, ["names"] = new JsonArray("cat", "dog") };
        var settings = DetectSettings.Parse(input, null);

        var parameters = settings.Parameters(320, 320, open: true);
        parameters.Remove("width");
        parameters.Remove("height");
        var again = DetectSettings.Parse(parameters, null);

        var others = DetectSettings.Layouts.Where(other => other != settings.Decoder.Layout).SelectMany(other => other.Keys).Except(settings.Decoder.Layout.Keys);
        Assert.Equal(DetectSettings.Keys.Except(others).Order(), parameters.Select(field => field.Key).Order());
        Assert.Equivalent(settings, again, strict: true);
    }

    [Theory]
    [InlineData("""{"layout":"grid"}""", null)]
    [InlineData("""{"size":16}""", null)]
    [InlineData("""{"letterbox":"middle"}""", null)]
    [InlineData("""{"fill":[1,2,3.5]}""", null)]
    [InlineData("""{"mean":[0.5,0.5]}""", null)]
    [InlineData("""{"deviation":[0,1,1]}""", null)]
    [InlineData("""{"channels":"rgba"}""", null)]
    [InlineData("""{"score":1.5}""", null)]
    [InlineData("""{"iou":-0.1}""", null)]
    [InlineData("""{"limit":0}""", null)]
    [InlineData("""{"names":[]}""", null)]
    [InlineData("""{"names":["cat",""]}""", null)]
    [InlineData("""{"names":"cat"}""", null)]
    [InlineData("""{"keypoints":-1}""", null)]
    [InlineData("""{"layout":"anchorBased","strides":[]}""", null)]
    [InlineData("""{"layout":"anchorBased","strides":[8,0]}""", null)]
    [InlineData("""{"layout":"anchorBased","anchors":0}""", null)]
    [InlineData("""{"strides":[8,16]}""", null)]
    [InlineData("""{"keypoints":5}""", """{"layout":"anchorBased"}""")]
    [InlineData("""{"colour":"red"}""", null)]
    [InlineData(null, """{"threshold":0.5}""")]
    [InlineData("""[640]""", null)]
    public void Settings_the_plugin_cant_read_fail_as_invalid_input(string? input, string? defaults)
    {
        var failure = Assert.Throws<PluginException>(() => DetectSettings.Parse(input is null ? null : JsonNode.Parse(input), defaults is null ? null : JsonNode.Parse(defaults)));

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
        Assert.False(failure.Retryable);
    }
}

public sealed class DetectFrameTests
{
    [Theory]
    [InlineData(1280, 720, 640, 640)]
    [InlineData(720, 1280, 640, 640)]
    [InlineData(50, 30, 640, 640)]
    [InlineData(1000, 1000, 640, 384)]
    public void A_picture_is_fitted_whole_its_shape_kept_in_the_middle_or_from_the_corner(int width, int height, int toWidth, int toHeight)
    {
        var centred = Detection.FrameOf(width, height, toWidth, toHeight, Letterbox.Centre);
        var cornered = Detection.FrameOf(width, height, toWidth, toHeight, Letterbox.TopLeft);

        Assert.True(centred.Width == toWidth || centred.Height == toHeight);
        Assert.InRange(centred.Width, 1, toWidth);
        Assert.InRange(centred.Height, 1, toHeight);
        var ratio = (double)width / height;
        Assert.Equal(ratio, (double)centred.Width / centred.Height, ratio * (1.0 / centred.Width + 1.0 / centred.Height));
        Assert.InRange((toWidth - centred.Width) - 2 * centred.Left, 0, 1);
        Assert.InRange((toHeight - centred.Height) - 2 * centred.Top, 0, 1);
        Assert.Equal((centred.Width, centred.Height, 0, 0), (cornered.Width, cornered.Height, cornered.Left, cornered.Top));
    }

    [Fact]
    public void An_object_comes_back_in_the_pictures_pixels_within_the_picture()
    {
        const int Width = 1280, Height = 720;
        var frame = Detection.FrameOf(Width, Height, 640, 640, Letterbox.Centre);
        double scale = (double)frame.Width / Width;
        float In(double value, int offset) => (float)(value * scale + offset);
        var inside = new Candidate(In(100, frame.Left), In(50, frame.Top), In(300, frame.Left), In(400, frame.Top), 0.9f, 2, [new Keypoint(In(200, frame.Left), In(60, frame.Top), 0.5f)]);
        var past = new Candidate(In(-100, frame.Left), In(-50, frame.Top), In(Width + 100, frame.Left), In(Height + 50, frame.Top), 0.8f, 0, null);

        var placed = Detection.Placed(inside, frame, Width, Height);
        var clipped = Detection.Placed(past, frame, Width, Height);

        Assert.Equal(new double[] { 100, 50, 300, 400, 200, 60 }, new[] { placed.Left, placed.Top, placed.Right, placed.Bottom, placed.Keypoints![0].X, placed.Keypoints[0].Y }.Select(value => (double)value), new Near(0.01));
        Assert.Equal((inside.Score, inside.Class, inside.Keypoints![0].Score), (placed.Score, placed.Class, placed.Keypoints[0].Score));
        Assert.Equal((0f, 0f, (float)Width, (float)Height), (clipped.Left, clipped.Top, clipped.Right, clipped.Bottom));
    }

    [Fact]
    public void Of_boxes_of_a_class_that_overlap_too_much_the_highest_scored_is_kept_and_other_classes_keep_theirs()
    {
        var best = Box(0, 0, 10, 10, 0.9f, 0);
        var overlapping = Box(1, 0, 11, 10, 0.8f, 0);
        var otherClass = Box(1, 0, 11, 10, 0.7f, 1);
        var touching = Box(8, 0, 18, 10, 0.6f, 0);
        var apart = Box(50, 50, 60, 60, 0.95f, 0);

        var kept = Detection.Suppress([touching, overlapping, best, otherClass, apart], 0.45);

        Assert.Equal([apart, best, otherClass, touching], kept);
        Assert.True(Detection.Overlap(best, overlapping) > 0.45);
        Assert.True(Detection.Overlap(best, touching) < 0.45);
    }

    [Fact]
    public void Overlap_is_the_intersection_over_the_union()
    {
        Assert.Equal(1.0, Detection.Overlap(Box(0, 0, 4, 4), Box(0, 0, 4, 4)));
        Assert.Equal(0.0, Detection.Overlap(Box(0, 0, 4, 4), Box(4, 0, 8, 4)));
        Assert.Equal(8.0 / (16 + 16 - 8), Detection.Overlap(Box(0, 0, 4, 4), Box(2, 0, 6, 4)), 6);
        Assert.Equal(0.0, Detection.Overlap(Box(0, 0, 0, 4), Box(0, 0, 0, 4)));
    }

    internal static Candidate Box(float left, float top, float right, float bottom, float score = 1, int @class = 0) => new(left, top, right, bottom, score, @class, null);

    private sealed class Near(double within) : IEqualityComparer<double>
    {
        public bool Equals(double x, double y) => Math.Abs(x - y) <= within;
        public int GetHashCode(double value) => 0;
    }
}

public sealed class DetectLayoutTests
{
    [Fact]
    public void Anchor_free_reads_each_anchors_box_its_best_class_and_its_keypoints()
    {
        // Three anchors, two classes, one keypoint: [1, 4 + 2 + 3, 3], each value's channel first.
        float[][] channels =
        [
            [100, 200, 300], [50, 60, 70], [20, 30, 40], [10, 10, 10],
            [0.1f, 0.2f, 0.8f], [0.9f, 0.1f, 0.3f],
            [101, 201, 301], [51, 61, 71], [0.4f, 0.5f, 0.6f],
        ];
        var output = new Output("output0", [1, channels.Length, 3], [.. channels.SelectMany(channel => channel)]);

        var decoded = Decoder(new JsonObject { ["keypoints"] = 1 }).Decode([output], 640, 640, 0.5f);

        Assert.Equal(2, decoded.Classes);
        Assert.Collection(decoded.Candidates,
            first => Assert.Equal(new Candidate(100 - 10, 50 - 5, 100 + 10, 50 + 5, 0.9f, 1, null) with { Keypoints = first.Keypoints }, first),
            second => Assert.Equal((300f - 20, 70f - 5, 0.8f, 0), (second.Left, second.Top, second.Score, second.Class)));
        Assert.Equal(new Keypoint(101, 51, 0.4f), decoded.Candidates[0].Keypoints!.Single());
    }

    [Theory]
    [InlineData(new long[] { 1, 6, 3 }, 1)]
    [InlineData(new long[] { 6, 3 }, 0)]
    [InlineData(new long[] { 1, 4, 3 }, 0)]
    public void Anchor_free_refuses_an_output_it_cant_read_as_invalid_input(long[] shape, int keypoints)
    {
        var output = new Output("output0", shape, new float[shape.Aggregate(1L, (all, size) => all * size)]);

        var failure = Assert.Throws<PluginException>(() => Decoder(new JsonObject { ["keypoints"] = keypoints }).Decode([output], 640, 640, 0.5f));

        Assert.Equal(Fields.Invalid("").Code, failure.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Anchor_based_finds_each_strides_outputs_by_their_rows_and_reads_boxes_and_keypoints_in_strides(bool batched)
    {
        // An input of 32 by 16, strides of 8 and 16, two anchors at each place: 4 × 2 × 2 = 16 rows, and 2 × 1 × 2 = 4.
        const int Width = 32, Height = 16;
        var decoder = Decoder(new JsonObject { ["layout"] = "anchorBased", ["strides"] = new JsonArray(8, 16), ["anchors"] = 2 });
        var outputs = new List<Output>();
        foreach (var (stride, rows) in new[] { (8, 16), (16, 4) })
        {
            var scores = new float[rows];
            // The second anchor of the place in the second column of the second row (x 1, y 1) of the finer grid; the first anchor of the coarser grid's second place (x 1, y 0).
            if (stride == 8) scores[(1 * (Width / 8) + 1) * 2 + 1] = 0.9f;
            else scores[1 * 2] = 0.7f;
            outputs.Add(Shaped($"scores{stride}", rows, 1, scores));
        }
        foreach (var (stride, rows) in new[] { (8, 16), (16, 4) }) outputs.Add(Shaped($"boxes{stride}", rows, 4, [.. Enumerable.Range(0, rows * 4).Select(at => (at % 4 + 1) * 0.5f)]));
        foreach (var (stride, rows) in new[] { (8, 16), (16, 4) }) outputs.Add(Shaped($"points{stride}", rows, 10, [.. Enumerable.Range(0, rows * 10).Select(at => at % 10 / 2 * (at % 2 == 0 ? 1f : -1f))]));
        // In the network's order: its scores, then its boxes, then its keypoints, each in the order of its strides.

        var decoded = decoder.Decode(outputs, Width, Height, 0.5f);

        Assert.Equal(1, decoded.Classes);
        Assert.Collection(decoded.Candidates,
            fine => Expect(fine, 8, 8, 8, 0.9f),
            coarse => Expect(coarse, 16, 16, 0, 0.7f));

        static void Expect(Candidate candidate, int stride, float x, float y, float score)
        {
            Assert.Equal((x - 0.5f * stride, y - 1f * stride, x + 1.5f * stride, y + 2f * stride, score), (candidate.Left, candidate.Top, candidate.Right, candidate.Bottom, candidate.Score));
            Assert.Equal(Enumerable.Range(0, 5).Select(point => new Keypoint(x + point * stride, y - point * stride, null)), candidate.Keypoints!);
        }

        Output Shaped(string name, int rows, int values, float[] data) => new(name, batched ? [1, rows, values] : [rows, values], data);
    }

    [Fact]
    public void Anchor_based_refuses_strides_or_anchors_that_arent_the_networks_and_a_size_a_stride_doesnt_divide()
    {
        Output[] outputs = [new("scores", [8, 1], new float[8]), new("boxes", [8, 4], new float[32]), new("scores2", [2, 1], new float[2]), new("boxes2", [2, 4], new float[8])];
        var twoStrides = Decoder(new JsonObject { ["layout"] = "anchorBased", ["strides"] = new JsonArray(8, 16), ["anchors"] = 2 });
        var oneStride = Decoder(new JsonObject { ["layout"] = "anchorBased", ["strides"] = new JsonArray(8), ["anchors"] = 2 });
        var anchors = Decoder(new JsonObject { ["layout"] = "anchorBased", ["strides"] = new JsonArray(8, 16), ["anchors"] = 1 });

        Assert.Empty(twoStrides.Decode(outputs, 16, 16, 0.5f).Candidates);
        foreach (var failure in new[]
        {
            Assert.Throws<PluginException>(() => oneStride.Decode(outputs, 16, 16, 0.5f)),
            Assert.Throws<PluginException>(() => anchors.Decode(outputs, 16, 16, 0.5f)),
            Assert.Throws<PluginException>(() => twoStrides.Decode([outputs[1], outputs[0], outputs[2], outputs[3]], 16, 16, 0.5f)),
            Assert.Throws<PluginException>(() => twoStrides.Check(24, 16)),
        })
            Assert.Equal(Fields.Invalid("").Code, failure.Code);
    }

    private static IDetectionDecoder Decoder(JsonObject input) => DetectSettings.Parse(input, null).Decoder;
}

public sealed class LinearResizeTests
{
    [Fact]
    public void Each_pixel_weighs_the_two_nearest_by_its_centre_mapped_back_as_OpenCV_maps_it()
    {
        var picture = new Picture(2, 1, 4, [0, 0, 0, 255, 255, 255, 255, 255]);

        var resized = Resampling.Linear(picture, 4, 1, 0, 0, 4, 1, [9, 9, 9]);

        // (x + 0.5) × 2 / 4 − 0.5: −0.25, 0.25, 0.75 and 1.25, clamped to the picture's two pixels.
        double[] expected = [0, 255 * 0.25, 255 * 0.75, 255];
        Assert.Equal(expected.Select(value => (byte)Math.Floor(value + 0.5)), resized.Where((_, at) => at % 3 == 0));
    }

    [Theory]
    [InlineData(40, 30, 16, 12)]
    [InlineData(10, 10, 37, 37)]
    public void A_picture_of_one_colour_resizes_to_that_colour(int width, int height, int toWidth, int toHeight)
    {
        byte[] colour = [200, 30, 90];

        var resized = Resampling.Linear(ResamplingTests.Solid(width, height, colour, 255), toWidth, toHeight, 0, 0, toWidth, toHeight, [128, 128, 128]);

        Assert.All(Enumerable.Range(0, toWidth * toHeight), pixel => Assert.Equal(colour, resized[(pixel * 3)..(pixel * 3 + 3)]));
    }

    [Fact]
    public void Transparency_shows_the_fill_and_so_does_the_window_past_the_picture()
    {
        byte[] colour = [200, 30, 90], fill = [10, 250, 128];
        const byte Alpha = 64;

        var half = Resampling.Linear(ResamplingTests.Solid(20, 20, colour, Alpha), 10, 10, 0, 0, 10, 10, fill);
        var padded = Resampling.Linear(ResamplingTests.Solid(20, 20, colour, 255), 10, 10, -3, 0, 16, 10, fill);

        for (var channel = 0; channel < 3; channel++) Assert.Equal((colour[channel] * Alpha + fill[channel] * (255 - Alpha)) / 255.0, half[channel], 1.0);
        Assert.Equal(fill, padded[..3]);
        Assert.Equal(colour, padded[(3 * 3)..(3 * 3 + 3)]);
        Assert.Equal(fill, padded[(13 * 3)..(13 * 3 + 3)]);
    }
}

/// <summary>
/// <c>image.detect</c> through the plugin, on ONNX Runtime's CPU build, which the tests carry, with networks written by hand
/// (<see cref="TinyNetworks.Spots"/>, <see cref="TinyNetworks.Faces"/>, <see cref="TinyNetworks.Whole"/>) whose objects are
/// where the picture is bright: with no normalisation, a score is a colour as the network saw it, from 0 to 1.
/// </summary>
public sealed class DetectionTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("taiverns-detect-");
    private readonly OnnxPlugin plugin = new();

    public DetectionTests() => plugin.LoadEngine(new DirectoryInfo(Path.Combine(AppContext.BaseDirectory, "runtimes", Rid, "native")), null, (_, _) => { });

    public void Dispose()
    {
        plugin.Unload();
        folder.Delete(recursive: true);
    }

    private static string Rid => $"{(OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux")}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";

    [Fact]
    public async Task Each_object_comes_back_in_the_pictures_pixels_with_its_class_its_name_and_its_keypoints()
    {
        // The network sees 16 by 16; the picture, 64 by 32, is fitted to 16 by 8, a quarter of its size, 4 rows down.
        const int Side = 16, Width = 64, Height = 32, Scale = Width / Side, Down = (Side - Height / Scale) / 2;
        var model = await LoadAsync(TinyNetworks.Spots(Side, 1, keypoints: 1), new JsonObject { ["keypoints"] = 1, ["score"] = 0.9, ["limit"] = 1000, ["names"] = new JsonArray("red", "green", "blue") });
        // A red square and a blue one, each 16 pixels a side, on its edges with the network's own pixels: 4 by 4 of them, wholly of its colour.
        var picture = Blocks(Width, Height, ((16, 8), [255, 0, 0]), ((40, 8), [0, 0, 255]));
        var context = new Context(Work(), CancellationToken.None);

        var todo = await plugin.RunAsync(Job(model, (null, [picture])), context).OnlyAsync();

        var detections = Detections(todo);
        Assert.Equal((Width, Height), (todo.Output!["width"]!.GetValue<int>(), todo.Output["height"]!.GetValue<int>()));
        foreach (var (@class, name, left) in new[] { (0, "red", 16), (2, "blue", 40) })
        {
            var ofClass = detections.Where(detection => detection["class"]!.GetValue<int>() == @class).ToList();
            Assert.Equal(16, ofClass.Count);
            Assert.All(ofClass, detection =>
            {
                var box = Box(detection);
                Assert.Equal(name, detection["name"]!.GetValue<string>());
                Assert.Equal((double)Scale, box.Width, 4);
                Assert.Equal((double)Scale, box.Height, 4);
                Assert.InRange(box.X + box.Width / 2, left, left + 16);
                Assert.InRange(box.Y + box.Height / 2, 8, 8 + 16);
                // The keypoint is a pixel of the network's right of the box's centre; its score as the network gave it.
                var point = Assert.Single(detection["keypoints"]!.AsArray())!;
                Assert.Equal(box.X + box.Width / 2 + Scale, point["x"]!.GetValue<float>(), 4);
                Assert.Equal(box.Y + box.Height / 2, point["y"]!.GetValue<float>(), 4);
                Assert.Equal(0.5f, point["score"]!.GetValue<float>());
            });
        }
        Assert.Equal(detections.Count, detections.Count(detection => detection["class"]!.GetValue<int>() is 0 or 2));
        Assert.Equal((Side, Side), (todo.Parameters!["width"]!.GetValue<int>(), todo.Parameters["height"]!.GetValue<int>()));
        Assert.All(context.Reported, progress => Assert.Equal(Detection.Stage, progress.Stage));
        Assert.Equal(Down, Detection.FrameOf(Width, Height, Side, Side, Letterbox.Centre).Top);
    }

    [Fact]
    public async Task Overlapping_boxes_of_a_class_leave_one_and_the_limit_keeps_the_highest_scored()
    {
        // Boxes 3 pixels a side, a pixel apart, overlap by a half: of each class's, one in two is kept along a row.
        var model = await LoadAsync(TinyNetworks.Spots(16, 3), new JsonObject { ["score"] = 0.5 });
        // A faint red stripe and a bright one, one pixel of the network high each.
        var picture = new FileInfo(Picture(Stripes(16, 16, (3, 150), (9, 250))));

        var all = await plugin.RunAsync(Job(model, (null, [picture])), new Context(Work(), CancellationToken.None)).OnlyAsync();
        var limited = await plugin.RunAsync(Job(model, (new JsonObject { ["limit"] = 3 }, [picture])), new Context(Work(), CancellationToken.None)).OnlyAsync();

        var kept = Detections(all);
        Assert.Equal(2 * 8, kept.Count);
        Assert.All(kept, detection => Assert.Equal(0, detection["class"]!.GetValue<int>()));
        Assert.Equal(kept.Select(Score).OrderDescending(), kept.Select(Score));
        var few = Detections(limited);
        Assert.Equal(3, few.Count);
        Assert.All(few, detection => Assert.Equal(kept[0]["score"]!.GetValue<float>(), Score(detection)));
    }

    [Fact]
    public async Task A_transparent_picture_shows_the_fill_and_objects_in_the_padding_are_left_out()
    {
        const int Side = 16;
        var model = await LoadAsync(TinyNetworks.Spots(Side, 1), new JsonObject { ["score"] = 0.9, ["limit"] = 1000, ["fill"] = new JsonArray(255, 255, 255) });
        var clear = new FileInfo(Picture(ResamplingTests.Solid(64, 32, [0, 0, 0], 0)));

        var todo = await plugin.RunAsync(Job(model, (null, [clear])), new Context(Work(), CancellationToken.None)).OnlyAsync();

        // White everywhere, the padding too; but only the pixels the picture is fitted to are in it.
        var frame = Detection.FrameOf(64, 32, Side, Side, Letterbox.Centre);
        Assert.Equal(frame.Width * frame.Height, Detections(todo).Count);
        Assert.All(Detections(todo), detection => Assert.InRange(Box(detection).Y, 0, 32));
    }

    [Fact]
    public async Task Anchor_based_networks_give_faces_at_their_anchors_with_five_keypoints()
    {
        // The network sees 32 by 32; the picture, 64 by 64, is fitted to it at half its size.
        var model = await LoadAsync(TinyNetworks.Faces(32, [8, 16], anchors: 2), new JsonObject { ["layout"] = "anchorBased", ["strides"] = new JsonArray(8, 16), ["score"] = 0.9, ["names"] = new JsonArray("face") });
        // White where the finer grid's place (1, 1) sees, 8 to 16 of the network's pixels each way: a stride of 8 from the corner.
        var picture = Blocks(64, 64, ((16, 16), [255, 255, 255]));

        var todo = await plugin.RunAsync(Job(model, (null, [picture])), new Context(Work(), CancellationToken.None)).OnlyAsync();

        // Its two anchors give the same box, of which one is kept: a stride round the anchor at (8, 8), twice that in the picture.
        var face = Assert.Single(Detections(todo));
        var box = Box(face);
        Assert.Equal((0.0, 0.0, 32.0, 32.0), (box.X, box.Y, box.Width, box.Height));
        Assert.Equal("face", face["name"]!.GetValue<string>());
        var points = face["keypoints"]!.AsArray();
        Assert.Equal(5, points.Count);
        for (var point = 0; point < points.Count; point++)
        {
            Assert.Equal(2 * (8 + point * 0.25f * 8), points[point]!["x"]!.GetValue<float>(), 4);
            Assert.Equal(2 * (8 + point * 0.25f * 8), points[point]!["y"]!.GetValue<float>(), 4);
            Assert.Null(points[point]!["score"]);
        }
        Assert.Equal(new JsonArray(8, 16).ToJsonString(), todo.Parameters!["strides"]!.ToJsonString());
    }

    [Fact]
    public async Task A_network_that_leaves_its_size_open_takes_the_todos_size_or_the_plugins()
    {
        var model = await LoadAsync(TinyNetworks.Whole(0, 0, 4096, 4096), null);
        var picture = new FileInfo(Picture(ResamplingTests.Solid(40, 20, [255, 0, 0], 255)));

        var result = await plugin.RunAsync(Job(model, (null, [picture]), (new JsonObject { ["size"] = 320 }, [picture])), new Context(Work(), CancellationToken.None));

        Assert.Equal(DetectSettings.DefaultSize, result.Todos[0].Parameters!["width"]!.GetValue<int>());
        Assert.Equal(DetectSettings.DefaultSize, result.Todos[0].Parameters!["size"]!.GetValue<int>());
        Assert.Equal((320, 320), (result.Todos[1].Parameters!["width"]!.GetValue<int>(), result.Todos[1].Parameters!["height"]!.GetValue<int>()));
        // One anchor over the whole input: the whole picture, whose red is half of what the network sees, the padding the rest.
        Assert.All(result.Todos, todo =>
        {
            var detection = Assert.Single(Detections(todo));
            Assert.Equal((0.0, 0.0, 40.0, 20.0), Box(detection));
            Assert.Equal((255 + DetectSettings.YoloGrey[0]) / 2 / 255, Score(detection), 2);
        });
    }

    [Fact]
    public async Task A_todo_of_no_picture_or_of_two_and_a_size_the_network_doesnt_take_fail_alone_as_invalid_input()
    {
        var model = await LoadAsync(TinyNetworks.Spots(16, 1), null);
        var picture = new FileInfo(Picture(ResamplingTests.Solid(10, 10, [1, 2, 3], 255)));

        var result = await plugin.RunAsync(Job(model, (null, []), (null, [picture]), (null, [picture, picture]), (new JsonObject { ["size"] = 32 }, [picture])), new Context(Work(), CancellationToken.None));

        Assert.Equal(Fields.Invalid("").Code, result.Todos[0].Error?.Code);
        Assert.Null(result.Todos[1].Error);
        Assert.Equal(Fields.Invalid("").Code, result.Todos[2].Error?.Code);
        Assert.Equal(Fields.Invalid("").Code, result.Todos[3].Error?.Code);
    }

    [Fact]
    public async Task A_layout_or_names_that_arent_the_networks_are_invalid_input()
    {
        var model = await LoadAsync(TinyNetworks.Spots(16, 1), null);
        var picture = new FileInfo(Picture(ResamplingTests.Solid(10, 10, [1, 2, 3], 255)));
        JsonObject[] inputs = [new() { ["layout"] = "anchorBased" }, new() { ["names"] = new JsonArray("cat", "dog") }, new() { ["keypoints"] = 1 }];

        var result = await plugin.RunAsync(Job(model, [.. inputs.Select(input => ((JsonNode?)input, new[] { picture }))]), new Context(Work(), CancellationToken.None));

        Assert.All(result.Todos, todo => Assert.Equal(Fields.Invalid("").Code, todo.Error?.Code));
    }

    [Fact]
    public async Task A_network_that_takes_no_picture_fails_for_good()
    {
        var model = await LoadAsync(TinyNetworks.Passing(1, 3, 8), null);

        var failure = await Assert.ThrowsAsync<PluginException>(() => plugin.RunAsync(Job(model, (null, [new FileInfo(Picture(ResamplingTests.Solid(4, 4, [1, 2, 3], 255)))])), new Context(Work(), CancellationToken.None)).OnlyAsync());

        Assert.False(failure.Retryable);
        Assert.NotEqual(Fields.Invalid("").Code, failure.Code);
    }

    [Fact]
    public async Task A_cancelled_job_stops()
    {
        var model = await LoadAsync(TinyNetworks.Spots(16, 1), null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plugin.RunAsync(Job(model, (null, [new FileInfo(Picture(ResamplingTests.Solid(4, 4, [1, 2, 3], 255)))])), new Context(Work(), new CancellationToken(canceled: true))));
    }

    [Fact]
    public void The_plugin_runs_every_kind()
    {
        Assert.Equal([OnnxPlugin.Matte, OnnxPlugin.Embed, OnnxPlugin.Detect], plugin.Kinds);
    }

    private static List<JsonNode> Detections(TodoResult todo) => [.. todo.Output!["detections"]!.AsArray().Select(detection => detection!)];

    private static float Score(JsonNode detection) => detection["score"]!.GetValue<float>();

    private static (double X, double Y, double Width, double Height) Box(JsonNode detection)
    {
        var box = detection["box"]!;
        return (box["x"]!.GetValue<float>(), box["y"]!.GetValue<float>(), box["width"]!.GetValue<float>(), box["height"]!.GetValue<float>());
    }

    /// <summary>A black picture with squares of 16 pixels a side, each at its top left corner, of its colour.</summary>
    private FileInfo Blocks(int width, int height, params ((int X, int Y) At, byte[] Colour)[] blocks)
    {
        var pixels = new byte[width * height * 4];
        for (var pixel = 0; pixel < width * height; pixel++) pixels[pixel * 4 + 3] = 255;
        foreach (var ((left, top), colour) in blocks)
            for (var y = top; y < top + 16; y++)
            for (var x = left; x < left + 16; x++) colour.CopyTo(pixels, (y * width + x) * 4);
        return new FileInfo(Picture(new Picture(width, height, 4, pixels)));
    }

    /// <summary>A black picture with rows of red, each a row and a brightness.</summary>
    private static Picture Stripes(int width, int height, params (int Row, byte Red)[] stripes)
    {
        var pixels = new byte[width * height * 4];
        for (var pixel = 0; pixel < width * height; pixel++) pixels[pixel * 4 + 3] = 255;
        foreach (var (row, red) in stripes)
            for (var x = 0; x < width; x++) pixels[(row * width + x) * 4] = red;
        return new Picture(width, height, 4, pixels);
    }

    private async Task<ModelFiles> LoadAsync(byte[] network, JsonNode? defaults)
    {
        var file = new FileInfo(Path.Combine(folder.FullName, $"network-{Guid.NewGuid():N}.onnx"));
        await File.WriteAllBytesAsync(file.FullName, network);
        var model = new ModelFiles("my-detection-model", 1, [new ModelFile("model", file, Convert.ToHexStringLower(SHA256.HashData(network)))], defaults);
        await plugin.LoadAsync(model, CancellationToken.None);
        return model;
    }

    /// <summary>A picture as a todo's input file: a PNG named by its sha256.</summary>
    private string Picture(Picture picture)
    {
        var png = ImageFiles.Png(picture, []);
        var file = Path.Combine(folder.FullName, Convert.ToHexStringLower(SHA256.HashData(png)));
        File.WriteAllBytes(file, png);
        return file;
    }

    private DirectoryInfo Work() => folder.CreateSubdirectory($"work-{Guid.NewGuid():N}");

    private static Job Job(ModelFiles model, params (JsonNode? Input, FileInfo[] Pictures)[] todos) =>
        new($"job-{Guid.NewGuid():N}", OnnxPlugin.Detect, [.. todos.Select((todo, index) => new Todo(index + 1, todo.Input, todo.Pictures))], model, 1, null);

    private sealed class Context(DirectoryInfo work, CancellationToken cancellation) : IJobContext
    {
        public List<Progress> Reported { get; } = [];
        public CancellationToken Cancellation => cancellation;
        public DirectoryInfo WorkDirectory => work;
        public void Report(Progress progress) => Reported.Add(progress);
    }
}
