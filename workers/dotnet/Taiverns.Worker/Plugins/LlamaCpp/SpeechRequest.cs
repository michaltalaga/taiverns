using System.Text.Json.Nodes;
using Taiverns.Worker.Plugins.Sounds;

namespace Taiverns.Worker.Plugins.LlamaCpp;

/// <summary>
/// One recording asked for: a todo's input over its model version's defaults, the input's settings winning (DESIGN.md, "The
/// first plugins"). The script and the seed are the input's alone; the seed is random when it gives none. Without a voice
/// described, or a recording of one, the model makes one up.
/// </summary>
internal sealed record SpeechRequest(string Script, string? Voice, long? Seed, ISoundFormat Format)
{
    private const string InputWhat = "the todo's input", DefaultsWhat = "the model's defaults";

    /// <summary>The keys of a todo's input.</summary>
    public static IReadOnlySet<string> InputKeys { get; } = new HashSet<string> { "script", "voice", "seed", "format" };

    /// <summary>The keys of a model version's defaults: an input's, but the script and the seed.</summary>
    public static IReadOnlySet<string> DefaultKeys { get; } = new HashSet<string> { "voice", "format" };

    /// <summary>The request of an input, for a todo that brings a recording of the voice where <paramref name="recordedVoice"/> says so, which leaves no voice to describe.</summary>
    public static SpeechRequest Parse(JsonNode? input, JsonNode? defaults, bool recordedVoice = false)
    {
        var given = Fields.Of(input, InputWhat, InputKeys);
        var model = Fields.Of(defaults, DefaultsWhat, DefaultKeys);
        var settings = new Layered(given, model, InputWhat, DefaultsWhat);
        static string? Written(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

        var script = Fields.Text(given, "script", InputWhat);
        if (string.IsNullOrWhiteSpace(script)) throw Fields.Invalid("The todo's input needs a script: what is said.");
        var voice = Written(settings.Either("voice", (fields, what) => Fields.Text(fields, "voice", what)));
        if (voice is not null && voice.AsSpan().ContainsAny('(', ')')) throw Fields.Invalid("The voice's description takes no parentheses.");
        if (recordedVoice && Written(Fields.Text(given, "voice", InputWhat)) is not null) throw Fields.Invalid("The todo has both a voice described and a recording of one: it takes either.");
        return new SpeechRequest(
            script,
            recordedVoice ? null : voice,
            Fields.Whole(given, "seed", InputWhat, 0, int.MaxValue),
            settings.Either("format", (fields, what) => SoundFormats.Read(fields, "format", what)) ?? SoundFormats.Wav);
    }

    /// <summary>What the todo's output document keeps to make the recording again: what was asked for, and the seed.</summary>
    public JsonObject Parameters(long seed)
    {
        var parameters = new JsonObject { ["script"] = Script, ["seed"] = seed, ["format"] = Format.Name };
        if (Voice is not null) parameters["voice"] = Voice;
        return parameters;
    }
}
