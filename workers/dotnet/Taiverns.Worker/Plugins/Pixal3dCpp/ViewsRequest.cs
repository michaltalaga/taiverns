using System.Globalization;
using System.Text.Json.Nodes;
using StbImageSharp;
using Taiverns.Worker.Plugins.TrellisCpp;

namespace Taiverns.Worker.Plugins.Pixal3dCpp;

/// <summary>
/// One mesh asked of four views: a todo's input over its model version's defaults, the input's settings winning (DESIGN.md,
/// "The first plugins"). The seed is the input's alone, and random when it gives none. The resolution is what the geometry is
/// made at, 1024 or 1536: Pixal3D's four-view flows make the shape at 512 first and refine it, and have no texture at 512.
/// </summary>
internal sealed record ViewsRequest(long? Seed, int Resolution)
{
    public const int DefaultResolution = 1024;

    /// <summary>How many pictures a todo gives: Pixal3D's turntable, front, right, back and left.</summary>
    public const int ViewCount = 4;

    /// <summary>The resolutions Pixal3D makes geometry at from several views.</summary>
    public static IReadOnlyList<int> Resolutions { get; } = [1024, 1536];

    public const string InputWhat = "the todo's input", DefaultsWhat = "the model's defaults";

    /// <summary>The keys of a todo's input.</summary>
    public static IReadOnlySet<string> InputKeys { get; } = new HashSet<string> { "seed", "resolution" };

    /// <summary>The keys of a model version's defaults: an input's, but the seed.</summary>
    public static IReadOnlySet<string> DefaultKeys { get; } = new HashSet<string> { "resolution" };

    public static ViewsRequest Parse(JsonNode? input, JsonNode? defaults)
    {
        var given = Fields.Of(input, InputWhat, InputKeys);
        var model = Fields.Of(defaults, DefaultsWhat, DefaultKeys);
        var (fields, what) = given.ContainsKey("resolution") ? (given, InputWhat) : (model, DefaultsWhat);
        var resolution = Fields.Whole(fields, "resolution", what, 0, int.MaxValue) ?? DefaultResolution;
        if (!Resolutions.Contains(resolution)) throw Fields.Invalid($"resolution must be one of {string.Join(", ", Resolutions)} for a mesh of several views, not {resolution}.");
        var seed = Fields.Whole(given, "seed", InputWhat, 0, int.MaxValue);
        return new ViewsRequest(seed, resolution);
    }

    /// <summary>
    /// The todo's four pictures, as their bytes, in the order given: front, right, back, left. Each must be a picture the
    /// server reads (PNG, JPEG, BMP, GIF, TGA, PSD or HDR, by stb_image) with an alpha channel, since the server cuts out
    /// nothing of several views: the subject must come cut out.
    /// </summary>
    public static IReadOnlyList<byte[]> Views(string kind, Todo todo)
    {
        if (todo.Files.Count != ViewCount) throw Fields.Invalid($"{kind} of this model takes {ViewCount} pictures, front, right, back and left; the todo has {todo.Files.Count}.");
        return [.. todo.Files.Select((file, place) => View(File.ReadAllBytes(file.FullName), place))];
    }

    private static byte[] View(byte[] bytes, int place)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var info = ImageInfo.FromStream(stream);
        if (info is not { Width: > 0, Height: > 0 } read) throw Fields.Invalid($"The todo's file {place + 1} isn't a picture the server reads: PNG, JPEG, BMP, GIF, TGA, PSD or HDR.");
        if (read.ColorComponents is not (ColorComponents.GreyAlpha or ColorComponents.RedGreenBlueAlpha)) throw Fields.Invalid($"The todo's picture {place + 1} has no transparency: each view must come with its subject cut out.");
        return bytes;
    }

    /// <summary>What the todo's output document keeps to make the mesh again.</summary>
    public JsonObject Parameters(long seed) => new() { ["seed"] = seed, ["resolution"] = Resolution };
}

/// <summary>
/// Four views asked of pixal3d.cpp's server: a POST /generate-mv of each picture as view0 to view3, which the server takes in
/// that order as its turntable's front, right, back and left, at elevation 0 and a field of view of 20°.
/// </summary>
internal sealed record ViewsAsk(IReadOnlyList<byte[]> Views, long Seed, int Resolution) : IMeshAsk
{
    /// <summary>
    /// How large the subject is in the views, which the server can't work out without cameras of its own: 1 for views framed
    /// as Pixal3D's are, the subject about 85% of the height, at the same scale in all four, and centred.
    /// </summary>
    public const double MeshScale = 1.0;

    public string Endpoint => "generate-mv";

    public MultipartFormDataContent Form()
    {
        var form = new MultipartFormDataContent();
        for (var place = 0; place < Views.Count; place++) form.Add(TrellisServer.Picture(Views[place]), $"view{place}", $"view{place}.png");
        form.Add(new StringContent(Seed.ToString(CultureInfo.InvariantCulture)), "seed");
        form.Add(new StringContent(Resolution.ToString(CultureInfo.InvariantCulture)), "resolution");
        form.Add(new StringContent(MeshScale.ToString(CultureInfo.InvariantCulture)), "mesh_scale");
        return form;
    }
}
