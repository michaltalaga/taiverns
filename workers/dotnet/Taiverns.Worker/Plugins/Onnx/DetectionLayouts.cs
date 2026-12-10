using System.Text.Json.Nodes;

namespace Taiverns.Worker.Plugins.Onnx;

/// <summary>
/// A way detection networks lay out what they give, which <c>image.detect</c> reads by the <c>layout</c> setting
/// (<see cref="DetectSettings.Layouts"/>), with settings of its own: the typed extension point of its decoders
/// (CONTEXT.md, decision 57). A layout reads networks of a shape, not one network: a network the layouts can't read needs
/// a layout of its own.
/// </summary>
internal interface IDetectionLayout
{
    /// <summary>The name the <c>layout</c> setting gives it.</summary>
    string Name { get; }

    /// <summary>Its own settings, beside the kind's; another layout's are refused with it.</summary>
    IReadOnlySet<string> Keys { get; }

    /// <summary>The layout's decoder, with its own settings: the todo's input's over the model's defaults.</summary>
    IDetectionDecoder Read(Layered fields);
}

/// <summary>A layout with its settings read: what it asks of the network, and how it reads what comes out.</summary>
internal interface IDetectionDecoder
{
    IDetectionLayout Layout { get; }

    /// <summary>The outputs to ask the network for, by name; null for all of them.</summary>
    IReadOnlyList<string>? Outputs(OnnxModel model);

    /// <summary>Refuses, as invalid input, a size of the network's input the layout can't read the outputs of, before the network runs.</summary>
    void Check(int width, int height);

    /// <summary>Each object scored at <paramref name="score"/> or above, in the pixels of the network's input of <paramref name="width"/> by <paramref name="height"/>. Outputs it can't read are invalid input: the layout isn't the network's.</summary>
    Decoded Decode(IReadOnlyList<Output> outputs, int width, int height, float score);

    /// <summary>Its own settings as used, into the todo's record.</summary>
    void Record(JsonObject parameters);
}

/// <summary>
/// <c>anchorFree</c>: one output shaped <c>[1, 4 + classes + keypoints × 3, anchors]</c>, as YOLO's from v8 on give it: for
/// each anchor, its box's centre and size, its score for each class, and for each keypoint, where it is and how sure the
/// network is of it. The scores are taken as they are, from 0 to 1, and an anchor's class is its best. <c>keypoints</c>
/// says how many each object has, none when not given.
/// </summary>
internal sealed class AnchorFree : IDetectionLayout
{
    public const int MostKeypoints = 100;

    public string Name => "anchorFree";

    public IReadOnlySet<string> Keys { get; } = new HashSet<string> { "keypoints" };

    public IDetectionDecoder Read(Layered fields) => new Decoder(this, fields.Either("keypoints", (given, what) => Fields.Whole(given, "keypoints", what, 0, MostKeypoints)) ?? 0);

    internal sealed record Decoder(AnchorFree Of, int Keypoints) : IDetectionDecoder
    {
        public IDetectionLayout Layout => Of;

        public IReadOnlyList<string>? Outputs(OnnxModel model) => [model.Outputs[0].Name];

        public void Check(int width, int height) { }

        public Decoded Decode(IReadOnlyList<Output> outputs, int width, int height, float score)
        {
            var shown = Shape(outputs[0]);
            var keypoints = Keypoints > 0 ? $" + {Keypoints} keypoints × 3" : "";
            if (outputs[0].Shape is not [1, var channels, var anchors]) throw Fields.Invalid($"The network's output {shown} isn't the {Of.Name} layout's, [1, 4 + classes{keypoints}, anchors]: set layout to the network's.");
            var classes = (int)channels - 4 - 3 * Keypoints;
            if (classes < 1) throw Fields.Invalid($"The network's output {shown} has {channels} values for each anchor, too few for a box, a class{(Keypoints > 0 ? $" and {Keypoints} keypoints of 3 values" : "")}: check keypoints against the network's.");
            var (values, count) = (outputs[0].Values, (int)anchors);
            var found = new List<Candidate>();
            for (var anchor = 0; anchor < count; anchor++)
            {
                var (best, bestScore) = (0, float.NegativeInfinity);
                for (var at = 0; at < classes; at++)
                    if (values[(4 + at) * count + anchor] is var classScore && classScore > bestScore) (best, bestScore) = (at, classScore);
                if (!(bestScore >= score)) continue;
                float x = values[anchor], y = values[count + anchor], halfWidth = values[2 * count + anchor] / 2, halfHeight = values[3 * count + anchor] / 2;
                var points = Keypoints == 0 ? null : new Keypoint[Keypoints];
                for (var point = 0; point < Keypoints; point++)
                {
                    var at = 4 + classes + 3 * point;
                    points![point] = new Keypoint(values[at * count + anchor], values[(at + 1) * count + anchor], values[(at + 2) * count + anchor]);
                }
                found.Add(new Candidate(x - halfWidth, y - halfHeight, x + halfWidth, y + halfHeight, bestScore, best, points));
            }
            return new Decoded(classes, found);
        }

        public void Record(JsonObject parameters) => parameters["keypoints"] = Keypoints;
    }

    internal static string Shape(Output output) => $"{output.Name}, shaped [{string.Join(", ", output.Shape)}],";
}

/// <summary>
/// <c>anchorBased</c>: for each stride, the network's outputs of one row for each anchor of the stride's grid, in the
/// network's order: its scores, one for each class; its boxes, as the distances from the anchor to the box's left, top,
/// right and bottom; and its keypoints, where it gives them, as each one's distance across and down from the anchor. Each
/// distance is in strides. As SCRFD's face detectors give them, with five keypoints to a face. An output may be shaped
/// <c>[rows, values]</c> or <c>[1, rows, values]</c>.
/// <list type="bullet">
/// <item><c>strides</c>: the strides, from the finest, 8, 16 and 32 when not given. A stride's grid has a place every
/// stride pixels of the network's input, from its top left corner, (0, 0) the first, row by row, so each side of the input
/// must be a multiple of every stride.</item>
/// <item><c>anchors</c>: the anchors at each place, side by side in the rows, 2 when not given.</item>
/// </list>
/// The outputs of a stride are found by their rows, which its grid and its anchors make: scores, boxes and keypoints, the
/// last only where the network gives them. An output no stride reads means the strides or the anchors aren't the network's.
/// </summary>
internal sealed class AnchorBased : IDetectionLayout
{
    public const int MostStrides = 8, MostAnchors = 16;

    public static int[] DefaultStrides { get; } = [8, 16, 32];

    public const int DefaultAnchors = 2;

    public string Name => "anchorBased";

    public IReadOnlySet<string> Keys { get; } = new HashSet<string> { "strides", "anchors" };

    public IDetectionDecoder Read(Layered fields) => new Decoder(this,
        fields.Either("strides", (given, what) => Fields.Wholes(given, "strides", what, MostStrides, 1, 1024)) ?? DefaultStrides,
        fields.Either("anchors", (given, what) => Fields.Whole(given, "anchors", what, 1, MostAnchors)) ?? DefaultAnchors);

    internal sealed record Decoder(AnchorBased Of, int[] Strides, int Anchors) : IDetectionDecoder
    {
        public IDetectionLayout Layout => Of;

        public IReadOnlyList<string>? Outputs(OnnxModel model) => null;

        public void Check(int width, int height)
        {
            if (Strides.Distinct().Count() != Strides.Length) throw Fields.Invalid($"strides has a stride twice: [{string.Join(", ", Strides)}].");
            if (Strides.FirstOrDefault(stride => width % stride != 0 || height % stride != 0) is var stride and > 0)
                throw Fields.Invalid($"The network's input is {width} by {height}, which the stride {stride} doesn't divide: give a size that each of the strides, {string.Join(", ", Strides)}, divides.");
        }

        public Decoded Decode(IReadOnlyList<Output> outputs, int width, int height, float score)
        {
            var found = new List<Candidate>();
            var read = new HashSet<Output>();
            (int Classes, int? Keypoints)? first = null;
            foreach (var stride in Strides)
            {
                var columns = width / stride;
                var count = columns * (height / stride) * Anchors;
                var mine = outputs.Where(output => Rows(output) == count).ToList();
                if (mine.Count is not (2 or 3))
                    throw Fields.Invalid($"The stride {stride} has {count} anchors, {Anchors} at each place of its grid of {columns} by {height / stride}, and the network gives {mine.Count} outputs of {count} rows: the {Of.Name} layout reads two or three, its scores, its boxes and its keypoints. Check strides and anchors against the network's.");
                var (scores, boxes, points) = (mine[0], mine[1], mine.Count == 3 ? mine[2] : null);
                var these = (Classes: Width(scores), Keypoints: points is null ? (int?)null : Width(points) / 2);
                if (these.Classes < 1 || Width(boxes) != 4 || points is not null && Width(points) % 2 != 0 || first is { } before && before != these)
                    throw Fields.Invalid($"The stride {stride}'s outputs, {string.Join(" ", mine.Select(AnchorFree.Shape))} aren't the {Of.Name} layout's: scores, one for each class; boxes, of 4 values; and keypoints, of 2 values each; as many classes and keypoints for each stride.");
                first = these;
                var (classes, keypoints) = these;
                read.UnionWith(mine);
                for (var anchor = 0; anchor < count; anchor++)
                {
                    var (best, bestScore) = (0, float.NegativeInfinity);
                    for (var at = 0; at < classes; at++)
                        if (scores.Values[anchor * classes + at] is var classScore && classScore > bestScore) (best, bestScore) = (at, classScore);
                    if (!(bestScore >= score)) continue;
                    var place = anchor / Anchors;
                    float x = place % columns * stride, y = place / columns * stride;
                    var box = boxes.Values.AsSpan(anchor * 4, 4);
                    Keypoint[]? placed = null;
                    if (keypoints is { } many)
                    {
                        placed = new Keypoint[many];
                        for (var point = 0; point < many; point++)
                            placed[point] = new Keypoint(x + points!.Values[(anchor * many + point) * 2] * stride, y + points.Values[(anchor * many + point) * 2 + 1] * stride, null);
                    }
                    found.Add(new Candidate(x - box[0] * stride, y - box[1] * stride, x + box[2] * stride, y + box[3] * stride, bestScore, best, placed));
                }
            }
            if (outputs.FirstOrDefault(output => !read.Contains(output)) is { } other)
                throw Fields.Invalid($"The network's output {AnchorFree.Shape(other)} is of none of the strides, {string.Join(", ", Strides)}, with {Anchors} anchors at each place: check strides and anchors against the network's.");
            return new Decoded(first?.Classes ?? 0, found);
        }

        public void Record(JsonObject parameters)
        {
            parameters["strides"] = new JsonArray([.. Strides.Select(stride => (JsonNode)stride)]);
            parameters["anchors"] = Anchors;
        }

        /// <summary>The rows of an output shaped [rows, values] or [1, rows, values]; -1 for another shape.</summary>
        private static long Rows(Output output) => output.Shape switch { [var rows, _] => rows, [1, var rows, _] => rows, _ => -1 };

        private static int Width(Output output) => (int)output.Shape[^1];
    }
}
