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

    private const int LeastBpm = 30, MostBpm = 300;

    /// <summary>The keys of a todo's input.</summary>
    public static IReadOnlySet<string> InputKeys { get; } = new HashSet<string> { "prompt", "negativePrompt", "lyrics", "language", "bpm", "key", "seconds", "seed", "steps", "cfg", "format" };

    public static SongRequest Parse(JsonNode? input, JsonNode? defaults)
    {
        var fields = new SongFields(input, InputKeys, defaults);
        return new SongRequest(
            fields.Prompt("what the music is"),
            fields.Text("negativePrompt"),
            fields.Given("lyrics"),
            fields.Text("language"),
            fields.Either("bpm", (from, key, what) => Fields.Whole(from, key, what, LeastBpm, MostBpm)),
            fields.Text("key"),
            fields.Either("seconds", (from, key, what) => Fields.Number(from, key, what, LeastSeconds, MostSeconds)),
            fields.Seed(),
            fields.Steps(),
            fields.Cfg(),
            fields.Format());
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
