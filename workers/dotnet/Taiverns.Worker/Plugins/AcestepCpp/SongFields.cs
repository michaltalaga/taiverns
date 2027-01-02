using System.Text.Json.Nodes;
using Taiverns.Worker.Plugins.Sounds;

namespace Taiverns.Worker.Plugins.AcestepCpp;

/// <summary>A todo's input and its model version's defaults, as both of the plugin's kinds read them: a new song and a cover.</summary>
internal sealed class SongFields(JsonNode? input, IReadOnlySet<string> inputKeys, JsonNode? defaults)
{
    private const int MostSteps = 100, MostCfg = 100;

    private const string InputWhat = "the todo's input", DefaultsWhat = "the model's defaults";

    /// <summary>The keys of a model version's defaults, those of both kinds, since one model makes songs and covers: each kind passes over what only the other takes.</summary>
    public static IReadOnlySet<string> DefaultKeys { get; } = new HashSet<string> { "negativePrompt", "language", "bpm", "key", "seconds", "closeness", "steps", "cfg", "format" };

    private readonly JsonObject given = Fields.Of(input, InputWhat, inputKeys);

    private readonly JsonObject model = Fields.Of(defaults, DefaultsWhat, DefaultKeys);

    /// <summary>A setting of the input's, or the model's default.</summary>
    public T? Either<T>(string key, Func<JsonObject, string, string, T?> read) => given.ContainsKey(key) ? read(given, key, InputWhat) : read(model, key, DefaultsWhat);

    /// <summary>A text of the input's, or the model's default; an empty one is none.</summary>
    public string? Text(string key) => Written(Either(key, Fields.Text));

    /// <summary>A text that only the input gives; an empty one is none.</summary>
    public string? Given(string key) => Written(Fields.Text(given, key, InputWhat));

    /// <summary>The input's prompt, which says <paramref name="what"/>: every todo needs one.</summary>
    public string Prompt(string what) => Given("prompt") ?? throw Fields.Invalid($"The todo's input needs a prompt: {what}.");

    public long? Seed() => Fields.Whole(given, "seed", InputWhat, 0, int.MaxValue);

    public int? Steps() => Either("steps", (from, key, what) => Fields.Whole(from, key, what, 1, MostSteps));

    public double? Cfg() => Either("cfg", (from, key, what) => Fields.Number(from, key, what, 0, MostCfg));

    public ISoundFormat Format() => Either("format", SoundFormats.Read) ?? SoundFormats.Wav;

    private static string? Written(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
}
