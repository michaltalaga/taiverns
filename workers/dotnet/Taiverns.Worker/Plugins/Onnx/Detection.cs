using System.Text.Json.Nodes;
using Microsoft.ML.OnnxRuntime.Tensors;
using Taiverns.Client;

namespace Taiverns.Worker.Plugins.Onnx;

/// <summary>Where the resized picture sits in the network's input: in the middle, the padding split on both sides, or in the top left corner, all the padding at the right and the bottom.</summary>
internal enum Letterbox { Centre, TopLeft }

/// <summary>
/// How a detection network takes a picture, and how what it gives is read (CONTEXT.md, decision 57). A model version's
/// defaults may give each setting, and a todo's input any of them, for its picture, over them; what neither gives is the
/// plugin's own, which are what the common detection networks were trained with.
/// <list type="bullet">
/// <item><see cref="Decoder"/>: the <c>layout</c> the network gives its outputs in, one of <see cref="Layouts"/>, the first
/// when not given, with that layout's own settings.</item>
/// <item><see cref="Size"/>: the side of the square the picture is fitted to where the network's input leaves its sides
/// open; a side the network fixes is that side.</item>
/// <item><see cref="Letterbox"/> and <see cref="Fill"/>: where the resized picture sits, its shape kept, and the colour of
/// the padding and behind its transparent parts: YOLO's grey, 114.</item>
/// <item><see cref="Mean"/>, <see cref="Deviation"/> and <see cref="Bgr"/>: each channel's, on a 0-to-1 scale, 0 and 1, and
/// the order the network takes the channels in.</item>
/// <item><see cref="Score"/>, <see cref="Iou"/> and <see cref="Limit"/>: the lowest score an object is kept with, how much
/// two boxes of a class may overlap before the lower is dropped, and the most objects kept.</item>
/// <item><see cref="Names"/>: each class's name, in the order of the network's classes.</item>
/// </list>
/// </summary>
internal sealed record DetectSettings(IDetectionDecoder Decoder, int? Size, Letterbox Letterbox, double[] Fill, double[] Mean, double[] Deviation, bool Bgr, double Score, double Iou, int Limit, string[]? Names)
{
    public const int DefaultSize = 640, DefaultLimit = 100, MostLimit = 1000, MostNames = 10_000;

    public const double DefaultScore = 0.25, DefaultIou = 0.45;

    public const string InputWhat = "the todo's input", DefaultsWhat = "the model's defaults";

    /// <summary>The colour YOLO's letterbox pads with, which the common detection networks were trained with.</summary>
    public static double[] YoloGrey { get; } = [114, 114, 114];

    /// <summary>
    /// The layouts the plugin decodes, by the name the <c>layout</c> setting gives, the first when it gives none: the typed
    /// extension point of decoders. A new layout is one more here, with its own settings.
    /// </summary>
    public static IReadOnlyList<IDetectionLayout> Layouts { get; } = [new AnchorFree(), new AnchorBased()];

    private static readonly string[] Common = ["layout", "size", "letterbox", "fill", "mean", "deviation", "channels", "score", "iou", "limit", "names"];

    /// <summary>Every setting of the kind: its own, and each layout's.</summary>
    public static IReadOnlySet<string> Keys { get; } = new HashSet<string>(Common.Concat(Layouts.SelectMany(layout => layout.Keys)));

    /// <summary>A todo's settings: its input's over its model version's defaults, over the plugin's own.</summary>
    public static DetectSettings Parse(JsonNode? input, JsonNode? defaults)
    {
        var fields = new Layered(Fields.Of(input, InputWhat, Keys), Fields.Of(defaults, DefaultsWhat, Keys), InputWhat, DefaultsWhat);
        var name = fields.Either("layout", (given, what) => Fields.Text(given, "layout", what));
        var layout = name is null ? Layouts[0] : Layouts.FirstOrDefault(layout => layout.Name == name) ?? throw Fields.Invalid($"layout in {fields.Where("layout")} must be {string.Join(" or ", Layouts.Select(layout => layout.Name))}, not {name}.");
        foreach (var other in Layouts.Where(other => other != layout))
            foreach (var key in other.Keys.Where(key => !layout.Keys.Contains(key)))
                if (fields.Where(key) is { } where) throw Fields.Invalid($"{key}, in {where}, is a setting of the {other.Name} layout, and the network's layout is {layout.Name}.");
        var fill = fields.Either("fill", (given, what) => Fields.Numbers(given, "fill", what, 3, 0, 255)) ?? YoloGrey;
        if (fill.Any(channel => channel != Math.Floor(channel))) throw Fields.Invalid("fill must be three whole numbers, a colour's red, green and blue, each from 0 to 255.");
        return new(
            layout.Read(fields),
            fields.Either("size", (given, what) => Fields.Whole(given, "size", what, 32, 4096)),
            fields.Either("letterbox", (given, what) => Fields.Choice(given, "letterbox", what, ("centre", Letterbox.Centre), ("topLeft", Letterbox.TopLeft))) ?? Letterbox.Centre,
            fill,
            fields.Either("mean", (given, what) => Fields.Numbers(given, "mean", what, 3, 0, 1)) ?? [0, 0, 0],
            fields.Either("deviation", (given, what) => Fields.Numbers(given, "deviation", what, 3, 0.001, 1)) ?? [1, 1, 1],
            fields.Either("channels", (given, what) => Fields.Choice(given, "channels", what, ("rgb", false), ("bgr", true))) ?? false,
            fields.Either("score", (given, what) => Fields.Number(given, "score", what, 0, 1)) ?? DefaultScore,
            fields.Either("iou", (given, what) => Fields.Number(given, "iou", what, 0, 1)) ?? DefaultIou,
            fields.Either("limit", (given, what) => Fields.Whole(given, "limit", what, 1, MostLimit)) ?? DefaultLimit,
            fields.Either("names", (given, what) => Fields.Texts(given, "names", what, MostNames)));
    }

    /// <summary>
    /// The settings as the todo's output document keeps them, each as it was used, to run it again: the layout's own among
    /// them, the size only where the network left a side open, and the width and height of the network's input.
    /// </summary>
    public JsonObject Parameters(int width, int height, bool open)
    {
        var parameters = new JsonObject
        {
            ["layout"] = Decoder.Layout.Name,
            ["size"] = open ? Size ?? DefaultSize : null,
            ["letterbox"] = Letterbox == Letterbox.TopLeft ? "topLeft" : "centre",
            ["fill"] = new JsonArray([.. Fill.Select(value => (JsonNode)(int)value)]),
            ["mean"] = new JsonArray([.. Mean.Select(value => (JsonNode)value)]),
            ["deviation"] = new JsonArray([.. Deviation.Select(value => (JsonNode)value)]),
            ["channels"] = Bgr ? "bgr" : "rgb",
            ["score"] = Score,
            ["iou"] = Iou,
            ["limit"] = Limit,
            ["names"] = Names is null ? null : new JsonArray([.. Names.Select(name => (JsonNode)name)]),
        };
        Decoder.Record(parameters);
        parameters["width"] = width;
        parameters["height"] = height;
        return parameters;
    }
}

/// <summary>An object the network found: its box, by its left, top, right and bottom; its score and its class; and its keypoints, where the network gives them.</summary>
internal sealed record Candidate(float Left, float Top, float Right, float Bottom, float Score, int Class, Keypoint[]? Keypoints)
{
    public float Width => Right - Left;

    public float Height => Bottom - Top;
}

/// <summary>A keypoint of an object, such as an eye of a face: where it is, and how sure the network is of it, where it says.</summary>
internal sealed record Keypoint(float X, float Y, float? Score);

/// <summary>What a layout read of a network's outputs: how many classes the network tells apart, and each object scored at the threshold or above, in the network's input's pixels.</summary>
internal sealed record Decoded(int Classes, IReadOnlyList<Candidate> Candidates);

/// <summary>
/// <c>image.detect</c>: the objects in a todo's picture, by a detection network (CONTEXT.md, decision 57). The picture is
/// <list type="number">
/// <item>fitted to the network's input with its shape kept, resized as OpenCV resizes (<see cref="Resampling.Linear"/>), and
/// padded with the fill, in the middle or from the top left corner (a letterbox);</item>
/// <item>normalised, each channel less its mean over its deviation, and handed over as one batch of three planes, in the
/// order the network takes them;</item>
/// <item>what the network gives is read by its layout's decoder (<see cref="IDetectionDecoder"/>) into objects scored at the
/// threshold or above, each with its box, its class and its keypoints;</item>
/// <item>of the boxes of a class that overlap more than the IoU allows, only the one scored highest is kept
/// (<see cref="Suppress"/>); and each box and keypoint is brought back to the picture's pixels, within it, the highest
/// scored first, up to the limit.</item>
/// </list>
/// The output is <c>{ "width", "height", "detections": [{ "box": { "x", "y", "width", "height" }, "score", "class", "name", "keypoints": [{ "x", "y", "score" }] }] }</c>.
/// </summary>
internal sealed class Detection : IOnnxTask
{
    public const string Stage = "detecting";

    /// <summary>The most objects read from a picture before the boxes that overlap are dropped, the highest scored first, as YOLO's own code caps them.</summary>
    public const int MostCandidates = 30_000;

    public string Kind => OnnxPlugin.Detect;

    public IReadOnlySet<string> InputKeys => DetectSettings.Keys;

    public TodoResult Run(OnnxModel model, Job job, Todo todo, IJobContext context)
    {
        var settings = DetectSettings.Parse(todo.Input, job.Model?.Defaults);
        var input = InputOf(model);
        var (width, height, open) = SizeOf(settings, input.Width, input.Height);
        settings.Decoder.Check(width, height);
        if (todo.Files.Count != 1) throw Fields.Invalid($"{Kind} looks in one picture, the todo's one file: it has {todo.Files.Count}. Post a todo for each picture.");
        context.Cancellation.ThrowIfCancellationRequested();
        context.Report(new Progress(Stage, 0, 1));

        var picture = ImageFiles.ReadRgba(todo.Files[0]);
        var frame = FrameOf(picture.Width, picture.Height, width, height, settings.Letterbox);
        var rgb = Resampling.Linear(picture, frame.Width, frame.Height, -frame.Left, -frame.Top, width, height, [.. settings.Fill.Select(channel => (byte)channel)]);
        var planes = Embedding.Planes(rgb, width, height, settings.Mean, settings.Deviation, settings.Bgr);
        var outputs = model.Run(input.Name, planes, [1, 3, height, width], settings.Decoder.Outputs(model), todo.Number == job.Todos[^1].Number, context.Cancellation);
        var decoded = settings.Decoder.Decode(outputs, width, height, (float)settings.Score);
        if (settings.Names is { } names && names.Length != decoded.Classes) throw Fields.Invalid($"names has {names.Length} names, and the network tells {decoded.Classes} classes apart: give a name for each.");
        var found = Suppress(decoded.Candidates, settings.Iou).Select(candidate => Placed(candidate, frame, picture.Width, picture.Height)).Where(candidate => candidate.Width > 0 && candidate.Height > 0).Take(settings.Limit).ToList();

        context.Report(new Progress(Stage, 1, 1));
        var output = new JsonObject { ["width"] = picture.Width, ["height"] = picture.Height, ["detections"] = new JsonArray([.. found.Select(candidate => Json(candidate, settings.Names))]) };
        return new TodoResult(output, [], Parameters: settings.Parameters(width, height, open));
    }

    /// <summary>The network's input, and the sides its shape fixes, null for a side it leaves open. A network that takes no picture of three channels isn't one for this kind.</summary>
    internal (string Name, int? Width, int? Height) InputOf(OnnxModel model)
    {
        if (model.Inputs is not [{ Type: TensorElementType.Float, Shape: [_, var channels, var height, var width] } input] || channels is not (3 or -1))
            throw new PluginException($"The model isn't a network {Kind} runs: it must take one picture, as floats shaped [1, 3, height, width].", "unknownModel");
        return (input.Name, width > 0 ? (int)width : null, height > 0 ? (int)height : null);
    }

    /// <summary>The network's input's width and height: a side it fixes, else the size; and whether it left a side open. A size given that isn't a side the network fixes is invalid input.</summary>
    internal static (int Width, int Height, bool Open) SizeOf(DetectSettings settings, int? networkWidth, int? networkHeight)
    {
        if (settings.Size is { } asked && ((networkWidth is { } fixedWidth && fixedWidth != asked) || (networkHeight is { } fixedHeight && fixedHeight != asked)))
            throw Fields.Invalid($"size is {asked}, but the network takes {networkWidth?.ToString() ?? "any width"} by {networkHeight?.ToString() ?? "any height"}.");
        var size = settings.Size ?? DetectSettings.DefaultSize;
        return (networkWidth ?? size, networkHeight ?? size, networkWidth is null || networkHeight is null);
    }

    /// <summary>The picture's size once fitted to the network's input, its shape kept, and where it sits in it.</summary>
    internal sealed record Frame(int Width, int Height, int Left, int Top);

    internal static Frame FrameOf(int width, int height, int toWidth, int toHeight, Letterbox letterbox)
    {
        var scale = Math.Min((double)toWidth / width, (double)toHeight / height);
        var (fittedWidth, fittedHeight) = (Math.Clamp((int)Math.Round(width * scale), 1, toWidth), Math.Clamp((int)Math.Round(height * scale), 1, toHeight));
        return letterbox == Letterbox.Centre ? new(fittedWidth, fittedHeight, (toWidth - fittedWidth) / 2, (toHeight - fittedHeight) / 2) : new(fittedWidth, fittedHeight, 0, 0);
    }

    /// <summary>
    /// The objects kept: of those of a class whose boxes overlap by more than <paramref name="iou"/> (their intersection over
    /// their union), the one scored highest, the next highest among the rest, and so on; the highest scored first, each class
    /// apart, so that two objects of different classes may share a place. The first <see cref="MostCandidates"/> alone are weighed.
    /// </summary>
    internal static List<Candidate> Suppress(IReadOnlyList<Candidate> candidates, double iou)
    {
        var kept = new List<Candidate>();
        var byClass = new Dictionary<int, List<Candidate>>();
        foreach (var candidate in candidates.OrderByDescending(candidate => candidate.Score).Take(MostCandidates))
        {
            if (!byClass.TryGetValue(candidate.Class, out var ofClass)) byClass[candidate.Class] = ofClass = [];
            if (ofClass.Any(other => Overlap(other, candidate) > iou)) continue;
            ofClass.Add(candidate);
            kept.Add(candidate);
        }
        return kept;
    }

    /// <summary>Two boxes' intersection over their union, 0 for boxes with no area.</summary>
    internal static double Overlap(Candidate a, Candidate b)
    {
        var across = Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left));
        var down = Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top));
        var intersection = (double)across * down;
        var union = (double)Math.Max(0, a.Width) * Math.Max(0, a.Height) + (double)Math.Max(0, b.Width) * Math.Max(0, b.Height) - intersection;
        return union > 0 ? intersection / union : 0;
    }

    /// <summary>An object in the network's input brought back to the picture's pixels, within the picture.</summary>
    internal static Candidate Placed(Candidate candidate, Frame frame, int width, int height)
    {
        double scaleX = (double)width / frame.Width, scaleY = (double)height / frame.Height;
        float X(float x) => (float)Math.Clamp((x - frame.Left) * scaleX, 0, width);
        float Y(float y) => (float)Math.Clamp((y - frame.Top) * scaleY, 0, height);
        return new(X(candidate.Left), Y(candidate.Top), X(candidate.Right), Y(candidate.Bottom), candidate.Score, candidate.Class, candidate.Keypoints?.Select(point => new Keypoint(X(point.X), Y(point.Y), point.Score)).ToArray());
    }

    /// <summary>An object as the todo's output gives it: its box by its top left corner and its size, its score, its class and the class's name, and its keypoints.</summary>
    internal static JsonObject Json(Candidate candidate, string[]? names)
    {
        var json = new JsonObject
        {
            ["box"] = new JsonObject { ["x"] = candidate.Left, ["y"] = candidate.Top, ["width"] = candidate.Width, ["height"] = candidate.Height },
            ["score"] = candidate.Score,
            ["class"] = candidate.Class,
        };
        if (names is not null) json["name"] = names[candidate.Class];
        if (candidate.Keypoints is { } keypoints)
            json["keypoints"] = new JsonArray([.. keypoints.Select(point => (JsonNode)(point.Score is { } score ? new JsonObject { ["x"] = point.X, ["y"] = point.Y, ["score"] = score } : new JsonObject { ["x"] = point.X, ["y"] = point.Y }))]);
        return json;
    }
}
