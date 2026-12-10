using System.Text.Json.Nodes;
using StbImageSharp;
using Taiverns.Worker.Plugins.StableDiffusionCpp;

namespace Taiverns.Worker.Plugins.TrellisCpp;

/// <summary>
/// One mesh asked for: a job's input over its model version's defaults, the input's settings winning (DESIGN.md, "The first
/// plugins"). The seed is the input's alone, and random when it gives none. The resolution is what the geometry is made at:
/// 512 in one pass, or 1024 or 1536, made from 512 in a second pass. <c>removeBackground</c> has the server cut the subject
/// out with BiRefNet; without it, a picture's own transparency is kept, and one without any is cut out by the server as it
/// can (with BiRefNet, if the model has it).
/// </summary>
internal sealed record MeshRequest(long? Seed, int Resolution, bool RemoveBackground)
{
    public const int DefaultResolution = 512;

    /// <summary>The resolutions trellis.cpp makes geometry at; above the first, the model needs its 1024 shape flow.</summary>
    public static IReadOnlyList<int> Resolutions { get; } = [512, 1024, 1536];

    public const string InputWhat = "the job's input", DefaultsWhat = "the model's defaults";

    /// <summary>The keys of a job's input.</summary>
    public static IReadOnlySet<string> InputKeys { get; } = new HashSet<string> { "seed", "resolution", "removeBackground" };

    /// <summary>The keys of a model version's defaults: an input's, but the seed.</summary>
    public static IReadOnlySet<string> DefaultKeys { get; } = new HashSet<string> { "resolution", "removeBackground" };

    /// <summary>The request, checked against the roles of the model's files: a resolution above 512, or the removal of the background, needs the file that makes it.</summary>
    public static MeshRequest Parse(JsonNode? input, JsonNode? defaults, IReadOnlySet<string> roles)
    {
        var given = Fields.Of(input, InputWhat, InputKeys);
        var model = Fields.Of(defaults, DefaultsWhat, DefaultKeys);
        T? Either<T>(string key, Func<JsonObject, string, string, T?> read) => given.ContainsKey(key) ? read(given, key, InputWhat) : read(model, key, DefaultsWhat);

        var resolution = Either("resolution", (fields, key, what) => Fields.Whole(fields, key, what, 0, int.MaxValue)) ?? DefaultResolution;
        if (!Resolutions.Contains(resolution)) throw Fields.Invalid($"resolution must be one of {string.Join(", ", Resolutions)}, not {resolution}.");
        if (resolution > DefaultResolution && !roles.Contains(TrellisCppPlugin.ShapeFlow1024)) throw Fields.Invalid($"A resolution of {resolution} needs the model's {TrellisCppPlugin.ShapeFlow1024} file, and this model has none: ask for {DefaultResolution}.");
        var removeBackground = Either("removeBackground", Fields.Flag) ?? false;
        if (removeBackground && !roles.Contains(TrellisCppPlugin.BiRefNet)) throw Fields.Invalid($"removeBackground needs the model's {TrellisCppPlugin.BiRefNet} file, and this model has none: send the picture cut out, with transparency.");
        var seed = Fields.Whole(given, "seed", InputWhat, 0, int.MaxValue);
        return new MeshRequest(seed, resolution, removeBackground);
    }

    /// <summary>
    /// The job's picture, as its bytes: the job's one file, which must be a picture the server reads (PNG, JPEG, BMP, GIF,
    /// TGA, PSD or HDR, by stb_image, as StbImageSharp reads them). The server is sent it as it is, its transparency with it.
    /// </summary>
    public static byte[] Picture(Job job)
    {
        if (job.Files is not [var file]) throw Fields.Invalid($"{job.Kind} takes one picture, as the job's only file; it has {job.Files.Count}.");
        var bytes = File.ReadAllBytes(file.FullName);
        using var stream = new MemoryStream(bytes, writable: false);
        if (ImageInfo.FromStream(stream) is not { Width: > 0, Height: > 0 }) throw Fields.Invalid("The job's file isn't a picture the server reads: PNG, JPEG, BMP, GIF, TGA, PSD or HDR.");
        return bytes;
    }

    /// <summary>What the record keeps to make the mesh again.</summary>
    public JsonObject Parameters(long seed) => new() { ["seed"] = seed, ["resolution"] = Resolution, ["removeBackground"] = RemoveBackground };
}
