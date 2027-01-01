using System.Text.Json.Nodes;
using Taiverns.Worker.Plugins.Sounds;

namespace Taiverns.Worker.Plugins.Sa3Cpp;

/// <summary>
/// One sound asked for, music or an effect: a todo's input over its model version's defaults, the input's settings winning
/// (DESIGN.md, "The first plugins"). The prompt and the seed are the input's alone; the seed is random when it gives none.
/// </summary>
internal sealed record SoundRequest(string Prompt, string? NegativePrompt, double Seconds, long? Seed, int Steps, double Cfg, ISoundFormat Format)
{
    /// <summary>What the models were made for: few steps, and one pass for each, with no guidance.</summary>
    public const int DefaultSteps = 8;

    public const double DefaultCfg = 1;

    /// <summary>The longest sound a model of the family makes: Stable Audio 3 Medium's 6 minutes 20.</summary>
    public const int MostSeconds = 380;

    private const int LeastSeconds = 1, MostSteps = 200, MostCfg = 100;

    private const string InputWhat = "the todo's input", DefaultsWhat = "the model's defaults";

    /// <summary>The keys of a todo's input.</summary>
    public static IReadOnlySet<string> InputKeys { get; } = new HashSet<string> { "prompt", "negativePrompt", "seconds", "seed", "steps", "cfg", "format" };

    /// <summary>The keys of a model version's defaults: an input's, but the prompt and the seed.</summary>
    public static IReadOnlySet<string> DefaultKeys { get; } = new HashSet<string> { "negativePrompt", "seconds", "steps", "cfg", "format" };

    /// <summary>The request, <paramref name="defaultSeconds"/> long where neither the input nor the defaults say.</summary>
    public static SoundRequest Parse(JsonNode? input, JsonNode? defaults, double defaultSeconds)
    {
        var given = Fields.Of(input, InputWhat, InputKeys);
        var model = Fields.Of(defaults, DefaultsWhat, DefaultKeys);
        T? Either<T>(string key, Func<JsonObject, string, string, T?> read) => given.ContainsKey(key) ? read(given, key, InputWhat) : read(model, key, DefaultsWhat);

        var prompt = Fields.Text(given, "prompt", InputWhat);
        if (string.IsNullOrWhiteSpace(prompt)) throw Fields.Invalid("The todo's input needs a prompt: what the sound is.");
        return new SoundRequest(
            prompt,
            Either("negativePrompt", Fields.Text),
            Either("seconds", (fields, key, what) => Fields.Number(fields, key, what, LeastSeconds, MostSeconds)) ?? defaultSeconds,
            Fields.Whole(given, "seed", InputWhat, 0, int.MaxValue),
            Either("steps", (fields, key, what) => Fields.Whole(fields, key, what, 1, MostSteps)) ?? DefaultSteps,
            Either("cfg", (fields, key, what) => Fields.Number(fields, key, what, 0, MostCfg)) ?? DefaultCfg,
            Either("format", SoundFormats.Read) ?? SoundFormats.Wav);
    }

    /// <summary>What the todo's output document keeps to make the sound again.</summary>
    public JsonObject Parameters(long seed)
    {
        var parameters = new JsonObject { ["prompt"] = Prompt, ["seconds"] = Seconds, ["seed"] = seed, ["steps"] = Steps, ["cfg"] = Cfg, ["format"] = Format.Name };
        if (NegativePrompt is not null) parameters["negativePrompt"] = NegativePrompt;
        return parameters;
    }
}
