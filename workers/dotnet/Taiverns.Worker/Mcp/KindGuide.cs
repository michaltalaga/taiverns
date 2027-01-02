using System.Text.Json.Nodes;
using Taiverns.Client;

namespace Taiverns.Worker.Mcp;

/// <summary>
/// What taiverns mcp tells an agent of the kinds of job there are, whether or not a model on the shelf runs them (CONTEXT.md,
/// decision 91): what each is for, the models that run it, and those to add for a plugin that has none there yet. An agent
/// that saw the shelf alone would take what is on it for all tAIverns can do.
/// </summary>
internal sealed class KindGuide(IReadOnlyList<IPlugin> plugins)
{
    /// <summary>Every kind this taiverns knows: those with a contract, and those its plugins run.</summary>
    public IReadOnlyList<string> Kinds { get; } = [.. KindContracts.All.Select(contract => contract.Kind).Union(plugins.SelectMany(plugin => plugin.Kinds)).Order(StringComparer.Ordinal)];

    /// <summary>Every kind, those only a model on the shelf names among them, each in a line.</summary>
    public JsonArray All(IReadOnlyList<Model> shelf) => Lines(Kinds.Union(shelf.SelectMany(model => model.Current.Kinds)).Order(StringComparer.Ordinal), shelf);

    /// <summary>The kinds that no model on the shelf runs, each in a line.</summary>
    public JsonArray NotOnShelf(IReadOnlyList<Model> shelf) => Lines(Kinds.Where(kind => !shelf.Any(model => Runs(model, kind))), shelf);

    /// <summary>A kind's contract in full, with what runs it.</summary>
    public JsonObject InFull(string kind, IReadOnlyList<Model> shelf)
    {
        var view = KindContracts.Find(kind) is { } contract ? contract.ToJson() : new JsonObject { ["kind"] = kind, ["contract"] = null, ["note"] = "tAIverns has no contract for this kind: what its input takes is its plugin's to say." };
        AddWhatRuns(view, kind, shelf);
        return view;
    }

    /// <summary>The models a plugin suggests, each with what add_model takes to put it on the shelf.</summary>
    public static IEnumerable<JsonObject> Suggested(IPlugin plugin) => plugin.Suggested.Select(model => new JsonObject
    {
        ["about"] = model.About,
        ["add_model"] = new JsonObject
        {
            ["name"] = model.Name,
            ["plugin"] = PluginNames.Of(plugin),
            ["kinds"] = Texts(plugin.Kinds),
            ["repo"] = model.Repo,
            ["files"] = new JsonObject(model.Files.Select(file => KeyValuePair.Create(file.Key, (JsonNode?)JsonValue.Create(file.Value)))),
        },
    });

    private JsonArray Lines(IEnumerable<string> kinds, IReadOnlyList<Model> shelf) => new([.. kinds.Select(kind =>
    {
        var line = new JsonObject { ["kind"] = kind, ["about"] = KindContracts.Find(kind)?.About };
        AddWhatRuns(line, kind, shelf);
        return line;
    })]);

    /// <summary>The kind's plugins and its models on the shelf; whether it needs one at all; and the models suggested by those of its plugins that have none there.</summary>
    private void AddWhatRuns(JsonObject view, string kind, IReadOnlyList<Model> shelf)
    {
        var running = plugins.Where(plugin => plugin.Kinds.Contains(kind)).ToList();
        var models = shelf.Where(model => Runs(model, kind)).ToList();
        view["plugins"] = Texts(running.Select(PluginNames.Of));
        view["models"] = Texts(models.Select(model => model.Name));
        if (running.Any(plugin => plugin.Roles.Count == 0)) view["needsModel"] = false;
        var suggested = running.Where(plugin => models.All(model => model.Current.Plugin != PluginNames.Of(plugin))).SelectMany(Suggested).ToList();
        if (suggested.Count > 0) view["suggested"] = new JsonArray([.. suggested]);
    }

    private static bool Runs(Model model, string kind) => model.Current.Kinds.Contains(kind);

    private static JsonArray Texts(IEnumerable<string> texts) => new([.. texts.Select(text => JsonValue.Create(text))]);
}
