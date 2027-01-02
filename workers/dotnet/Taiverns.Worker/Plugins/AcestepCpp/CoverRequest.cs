using System.Text.Json.Nodes;
using Taiverns.Worker.Plugins.Sounds;

namespace Taiverns.Worker.Plugins.AcestepCpp;

/// <summary>
/// One cover asked for, another version of a song a todo brings: a todo's input over its model version's defaults, the
/// input's settings winning (CONTEXT.md, decision 94). The prompt, the lyrics and the seed are the input's alone; the seed is random when it gives none. Without lyrics nothing is sung.
/// </summary>
internal sealed record CoverRequest(string Prompt, string? Lyrics, string? Language, double Closeness, long? Seed, int? Steps, double? Cfg, ISoundFormat Format)
{
    /// <summary>The longest song the server takes.</summary>
    public const int MostSeconds = 600;

    /// <summary>
    /// How much of the making follows the song when nothing says: with much less, its key and melody are lost; with much more,
    /// the prompt changes little of its style.
    /// </summary>
    public const double DefaultCloseness = 0.65;

    /// <summary>The keys of a todo's input.</summary>
    public static IReadOnlySet<string> InputKeys { get; } = new HashSet<string> { "prompt", "lyrics", "language", "closeness", "seed", "steps", "cfg", "format" };

    public static CoverRequest Parse(JsonNode? input, JsonNode? defaults)
    {
        var fields = new SongFields(input, InputKeys, defaults);
        return new CoverRequest(
            fields.Prompt("how the new version sounds"),
            fields.Given("lyrics"),
            fields.Text("language"),
            fields.Either("closeness", (from, key, what) => Fields.Number(from, key, what, 0, 1)) ?? DefaultCloseness,
            fields.Seed(),
            fields.Steps(),
            fields.Cfg(),
            fields.Format());
    }

    /// <summary>What the todo's output document keeps to make the cover again of the same song: what was asked for, and the seed.</summary>
    public JsonObject Parameters(long seed)
    {
        var parameters = new JsonObject { ["prompt"] = Prompt, ["closeness"] = Closeness, ["seed"] = seed, ["format"] = Format.Name };
        if (Lyrics is not null) parameters["lyrics"] = Lyrics;
        if (Language is not null) parameters["language"] = Language;
        if (Steps is not null) parameters["steps"] = Steps;
        if (Cfg is not null) parameters["cfg"] = Cfg;
        return parameters;
    }
}
