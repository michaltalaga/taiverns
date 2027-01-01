using System.Text.Json.Nodes;
using Taiverns.Worker.Plugins.Sounds;

namespace Taiverns.Worker.Plugins.AcestepCpp;

/// <summary>
/// One song asked for: a todo's input over its model version's defaults, the input's settings winning (DESIGN.md, "The first
/// plugins"). The prompt, the lyrics and the seed are the input's alone; the seed is random when it gives none. What is left
/// out, the model chooses: how long the song is, its tempo and its key, the steps and the guidance. Without lyrics nothing is
/// sung.
/// </summary>
internal sealed record SongRequest(string Prompt, string? NegativePrompt, string? Lyrics, string? Language, int? Bpm, string? Key, double? Seconds, long? Seed, int? Steps, double? Cfg, ISoundFormat Format)
{
    /// <summary>The song lengths ACE-Step 1.5 was made for.</summary>
    private const int LeastSeconds = 10, MostSeconds = 600;

    private const int LeastBpm = 30, MostBpm = 300, MostSteps = 100, MostCfg = 100;

    private const string InputWhat = "the todo's input", DefaultsWhat = "the model's defaults";

    /// <summary>The keys of a todo's input.</summary>
    public static IReadOnlySet<string> InputKeys { get; } = new HashSet<string> { "prompt", "negativePrompt", "lyrics", "language", "bpm", "key", "seconds", "seed", "steps", "cfg", "format" };

    /// <summary>The keys of a model version's defaults: an input's, but the prompt, the lyrics and the seed.</summary>
    public static IReadOnlySet<string> DefaultKeys { get; } = new HashSet<string> { "negativePrompt", "language", "bpm", "key", "seconds", "steps", "cfg", "format" };

    public static SongRequest Parse(JsonNode? input, JsonNode? defaults)
    {
        var given = Fields.Of(input, InputWhat, InputKeys);
        var model = Fields.Of(defaults, DefaultsWhat, DefaultKeys);
        T? Either<T>(string key, Func<JsonObject, string, string, T?> read) => given.ContainsKey(key) ? read(given, key, InputWhat) : read(model, key, DefaultsWhat);
        static string? Written(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

        return new SongRequest(
            Written(Fields.Text(given, "prompt", InputWhat)) ?? throw Fields.Invalid("The todo's input needs a prompt: what the music is."),
            Written(Either("negativePrompt", Fields.Text)),
            Written(Fields.Text(given, "lyrics", InputWhat)),
            Written(Either("language", Fields.Text)),
            Either("bpm", (fields, key, what) => Fields.Whole(fields, key, what, LeastBpm, MostBpm)),
            Written(Either("key", Fields.Text)),
            Either("seconds", (fields, key, what) => Fields.Number(fields, key, what, LeastSeconds, MostSeconds)),
            Fields.Whole(given, "seed", InputWhat, 0, int.MaxValue),
            Either("steps", (fields, key, what) => Fields.Whole(fields, key, what, 1, MostSteps)),
            Either("cfg", (fields, key, what) => Fields.Number(fields, key, what, 0, MostCfg)),
            Either("format", SoundFormats.Read) ?? SoundFormats.Wav);
    }

    /// <summary>What the todo's output document keeps to make the song again: what was asked for, and the seed.</summary>
    public JsonObject Parameters(long seed)
    {
        var parameters = new JsonObject { ["prompt"] = Prompt, ["seed"] = seed, ["format"] = Format.Name };
        if (NegativePrompt is not null) parameters["negativePrompt"] = NegativePrompt;
        if (Lyrics is not null) parameters["lyrics"] = Lyrics;
        if (Language is not null) parameters["language"] = Language;
        if (Bpm is not null) parameters["bpm"] = Bpm;
        if (Key is not null) parameters["key"] = Key;
        if (Seconds is not null) parameters["seconds"] = Seconds;
        if (Steps is not null) parameters["steps"] = Steps;
        if (Cfg is not null) parameters["cfg"] = Cfg;
        return parameters;
    }
}
