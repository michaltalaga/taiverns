using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taiverns.Worker.Plugins.StableDiffusionCpp;

/// <summary>
/// The settings a model version's defaults give the plugin for the context it loads the model into: the random number
/// generator (<c>rng</c>: "cpu", "cuda", "std_default"), flash attention in the diffusion model (<c>flashAttention</c>),
/// and whether the model takes an image's transparency as it is (<c>alpha</c>); other models get transparent parts on white.
/// </summary>
internal sealed record ModelSettings(string? Rng, bool? FlashAttention, bool Alpha)
{
    /// <summary>The keys of a model version's defaults for its context; the rest are <see cref="ImageRequest"/>'s.</summary>
    public static IReadOnlySet<string> Keys { get; } = new HashSet<string> { "rng", "flashAttention", "alpha" };

    public static ModelSettings From(JsonNode? defaults)
    {
        var fields = Fields.Of(defaults, ImageRequest.DefaultsWhat, new HashSet<string>([.. Keys, .. ImageRequest.DefaultKeys]));
        return new(Fields.Text(fields, "rng", ImageRequest.DefaultsWhat), Fields.Flag(fields, "flashAttention", ImageRequest.DefaultsWhat), Fields.Flag(fields, "alpha", ImageRequest.DefaultsWhat) ?? false);
    }
}

/// <summary>
/// One image asked for: a job's input over its model version's defaults, the input's settings winning. Absent settings are
/// left to the engine, which picks them for the model, but the size: given, or the input image's shape at about
/// <see cref="Megapixels"/>, or a square of it.
/// </summary>
internal sealed record ImageRequest(string Prompt, string? NegativePrompt, long? Seed, int? Width, int? Height, double Megapixels, int? Steps, double? Cfg, string? Sampler, string? Scheduler, double? Strength, bool? VaeTiling)
{
    /// <summary>The area of an image whose size isn't given: 1024 by 1024.</summary>
    public const double DefaultMegapixels = 1024 * 1024 / 1e6;

    /// <summary>Above this many pixels the VAE works in tiles unless told otherwise: in one piece it needs more GPU memory than 8 GB holds.</summary>
    public const long TiledAbovePixels = 1_200_000;

    public const string InputWhat = "the job's input", DefaultsWhat = "the model's defaults";

    /// <summary>The keys of a job's input.</summary>
    public static IReadOnlySet<string> InputKeys { get; } = new HashSet<string> { "prompt", "negativePrompt", "seed", "width", "height", "megapixels", "steps", "cfg", "sampler", "scheduler", "strength", "vaeTiling" };

    /// <summary>The keys of a model version's defaults for its images: an input's, but the prompt and the seed, and with a prefix for every prompt.</summary>
    public static IReadOnlySet<string> DefaultKeys { get; } = new HashSet<string>(InputKeys.Except(["prompt", "seed"])) { "promptPrefix" };

    public static ImageRequest Parse(JsonNode? input, JsonNode? defaults)
    {
        var given = Fields.Of(input, InputWhat, InputKeys);
        var model = Fields.Of(defaults, DefaultsWhat, new HashSet<string>([.. DefaultKeys, .. ModelSettings.Keys]));
        T? Either<T>(string key, Func<JsonObject, string, string, T?> read) => given.ContainsKey(key) ? read(given, key, InputWhat) : read(model, key, DefaultsWhat);

        var prompt = Fields.Text(given, "prompt", InputWhat);
        if (string.IsNullOrWhiteSpace(prompt)) throw Fields.Invalid($"{InputWhat} needs a prompt.");
        var width = Either("width", (fields, key, what) => Fields.Whole(fields, key, what, 64, 8192));
        var height = Either("height", (fields, key, what) => Fields.Whole(fields, key, what, 64, 8192));
        if (width is null != height is null) throw Fields.Invalid($"Give both a width and a height, or neither ({InputWhat}, or {DefaultsWhat}).");
        var strength = Either("strength", (fields, key, what) => Fields.Number(fields, key, what, 0, 1));
        if (strength is 0) throw Fields.Invalid("A strength of 0 changes nothing: give one above 0, up to 1.");
        return new(Fields.Text(model, "promptPrefix", DefaultsWhat) + prompt, Either("negativePrompt", Fields.Text), Fields.Long(given, "seed", InputWhat), width, height, Either("megapixels", (fields, key, what) => Fields.Number(fields, key, what, 0.01, 16)) ?? DefaultMegapixels,
            Either("steps", (fields, key, what) => Fields.Whole(fields, key, what, 1, 1000)), Either("cfg", (fields, key, what) => Fields.Number(fields, key, what, 0, 100)), Either("sampler", Fields.Text), Either("scheduler", Fields.Text), strength, Either("vaeTiling", Fields.Flag));
    }

    /// <summary>The size of the image to make: as given; else the first input image's shape, or a square, at about <see cref="Megapixels"/>, each side a multiple of 32.</summary>
    public (int Width, int Height) Size(Picture? input)
    {
        if (Width is { } width && Height is { } height) return (width, height);
        var (shapeWidth, shapeHeight) = input is null ? (1d, 1d) : (input.Width, input.Height);
        var scale = Math.Sqrt(Megapixels * 1e6 / (shapeWidth * shapeHeight));
        return (Align(shapeWidth * scale), Align(shapeHeight * scale));
    }

    /// <summary>The pass for this request, with its input images and seed.</summary>
    public Pass Pass(IReadOnlyList<Picture> images, long seed)
    {
        var (width, height) = Size(images.Count > 0 ? images[0] : null);
        return new Pass(Prompt, NegativePrompt, width, height, seed, Steps, Cfg, Sampler, Scheduler, Strength, VaeTiling ?? (long)width * height > TiledAbovePixels, images);
    }

    private static int Align(double side) => Math.Max(64, (int)Math.Round(side / 32) * 32);
}

/// <summary>An image to make, as the engine is asked for it. With a <see cref="Strength"/>, the first image is the one to change (image to image); without, the images are references the model reads, as edit models do.</summary>
internal sealed record Pass(string Prompt, string? NegativePrompt, int Width, int Height, long Seed, int? Steps, double? Cfg, string? Sampler, string? Scheduler, double? Strength, bool VaeTiling, IReadOnlyList<Picture> Images)
{
    /// <summary>What the record keeps of the pass, to make it again: every setting but the images, which the job's files are.</summary>
    public JsonObject Parameters() => new()
    {
        ["prompt"] = Prompt,
        ["negativePrompt"] = NegativePrompt,
        ["width"] = Width,
        ["height"] = Height,
        ["seed"] = Seed,
        ["steps"] = Steps,
        ["cfg"] = Cfg,
        ["sampler"] = Sampler,
        ["scheduler"] = Scheduler,
        ["strength"] = Strength,
        ["vaeTiling"] = VaeTiling,
    };
}

/// <summary>An image as rows of interleaved channels: 3 (RGB) or 4 (RGBA), 8 bits each.</summary>
internal sealed record Picture(int Width, int Height, int Channels, byte[] Pixels);

/// <summary>Reading a JSON object of settings, with a failure that says which setting is wrong and how.</summary>
internal static class Fields
{
    public static JsonObject Of(JsonNode? node, string what, IReadOnlySet<string> known)
    {
        if (node is null) return [];
        if (node is not JsonObject fields) throw Invalid($"{Capital(what)} must be an object.");
        if (fields.Select(field => field.Key).FirstOrDefault(key => !known.Contains(key)) is { } unknown) throw Invalid($"{Capital(what)} has {unknown}, which isn't a setting of the plugin's: {string.Join(", ", known.Order(StringComparer.Ordinal))}.");
        return fields;
    }

    public static string? Text(JsonObject fields, string key, string what) => Read(fields, key, what, "a string", JsonValueKind.String, value => value.GetValue<string>());

    public static bool? Flag(JsonObject fields, string key, string what) => Read<bool?>(fields, key, what, "true or false", JsonValueKind.True, value => value.GetValue<bool>());

    // A number is read from its text, so that it reads the same whether it came off the wire or was made in code.
    public static long? Long(JsonObject fields, string key, string what) => Read<long?>(fields, key, what, "a whole number", JsonValueKind.Number, value => long.TryParse(value.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : throw Invalid($"{key} in {what} must be a whole number."));

    public static int? Whole(JsonObject fields, string key, string what, int min, int max)
    {
        var number = Long(fields, key, what);
        return number is null ? null : number >= min && number <= max ? (int)number : throw Invalid($"{key} in {what} must be from {min} to {max}, not {number}.");
    }

    public static double? Number(JsonObject fields, string key, string what, double min, double max)
    {
        var number = Read<double?>(fields, key, what, "a number", JsonValueKind.Number, value => double.Parse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture));
        return number is null ? null : number >= min && number <= max ? number : throw Invalid($"{key} in {what} must be from {min} to {max}, not {number}.");
    }

    public static PluginException Invalid(string message) => new(message, "invalidInput");

    private static T? Read<T>(JsonObject fields, string key, string what, string kind, JsonValueKind expected, Func<JsonValue, T> read)
    {
        if (!fields.TryGetPropertyValue(key, out var node) || node is null) return default;
        var valueKind = node.GetValueKind();
        if (node is not JsonValue value || (valueKind != expected && !(expected == JsonValueKind.True && valueKind == JsonValueKind.False))) throw Invalid($"{key} in {what} must be {kind}.");
        return read(value);
    }

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];
}
