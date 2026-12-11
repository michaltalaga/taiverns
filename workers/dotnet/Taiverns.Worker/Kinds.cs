using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taiverns.Worker;

/// <summary>
/// A kind's contract (CONTEXT.md, decision 58): what a quest of the kind takes and gives back. It belongs to the quest
/// givers' side, which knows what it wants done and how, and is written once, in kinds/&lt;kind&gt;.json at the
/// repository's root. A plugin that runs the kind implements it, and the tests hold each built-in plugin to its kinds'
/// contracts; taiverns mcp tells an agent what a kind takes from it, and checks a quest's input against it before posting
/// it. The server never reads it: it knows nothing about AI.
/// </summary>
/// <param name="Kind">Such as image.generate.</param>
/// <param name="About">What a quest of the kind does, in a sentence or two.</param>
/// <param name="Files">What a todo's files are.</param>
/// <param name="Input">A todo's input, as a JSON Schema.</param>
/// <param name="Output">A todo's output, as a JSON Schema.</param>
/// <param name="Loot">What a todo's loot, its output files, is.</param>
/// <param name="Defaults">What a model version's defaults may hold for the kind, which a todo's input overrides; null where it is nothing but the input's settings.</param>
public sealed record KindContract(string Kind, string About, string Files, JsonObject Input, JsonObject Output, string Loot, string? Defaults = null)
{
    /// <summary>The settings a todo's input may give, by name.</summary>
    public IReadOnlyList<string> Settings => Input["properties"] is JsonObject properties ? properties.Select(property => property.Key).ToList() : [];

    /// <summary>What is wrong with a todo's input for this kind, each in a sentence; none for an input that fits. No input is an empty one.</summary>
    public IReadOnlyList<string> Problems(JsonNode? input) => SchemaCheck.Problems(Input, input ?? new JsonObject(), "input");

    /// <summary>The contract as JSON, as an agent reads it.</summary>
    public JsonObject ToJson() => new()
    {
        ["kind"] = Kind,
        ["about"] = About,
        ["files"] = Files,
        ["input"] = Input.DeepClone(),
        ["output"] = Output.DeepClone(),
        ["loot"] = Loot,
        ["defaults"] = Defaults ?? "Any of the input's settings.",
    };
}

/// <summary>The kinds' contracts, built into the worker from kinds/ at the repository's root.</summary>
public static class KindContracts
{
    private const string Prefix = "Taiverns.Worker.Kinds.";

    /// <summary>Every contract, by its kind's name.</summary>
    public static IReadOnlyList<KindContract> All { get; } = Load();

    public static KindContract? Find(string kind) => All.FirstOrDefault(contract => contract.Kind == kind);

    private static List<KindContract> Load()
    {
        var assembly = typeof(KindContracts).Assembly;
        var contracts = new List<KindContract>();
        foreach (var resource in assembly.GetManifestResourceNames().Where(name => name.StartsWith(Prefix, StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            contracts.Add(Parse(JsonNode.Parse(stream), resource[Prefix.Length..^".json".Length]));
        }
        return contracts;
    }

    /// <summary>A contract from its file, kinds/&lt;kind&gt;.json, whose name it must carry.</summary>
    internal static KindContract Parse(JsonNode? document, string fileKind)
    {
        if (document is not JsonObject fields) throw new InvalidDataException($"kinds/{fileKind}.json isn't a JSON object.");
        string Text(string name) => fields[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : throw new InvalidDataException($"kinds/{fileKind}.json has no {name}, as text.");
        JsonObject Schema(string name) => fields[name] as JsonObject ?? throw new InvalidDataException($"kinds/{fileKind}.json has no {name}, as a JSON Schema.");
        var kind = Text("kind");
        if (kind != fileKind) throw new InvalidDataException($"kinds/{fileKind}.json is the contract of {kind}: its file is named after its kind.");
        return new(kind, Text("about"), Text("files"), Schema("input"), Schema("output"), Text("loot"), fields["defaults"] is null ? null : Text("defaults"));
    }
}

/// <summary>
/// Checks a value against the part of JSON Schema the contracts use: type, enum, properties, required,
/// additionalProperties: false, items, minItems and maxItems, minimum, maximum and exclusiveMinimum. Enough to tell an agent
/// of a typo or a value out of range before its quest goes, which the plugin would otherwise fail as invalid input. A null
/// value is one not given, as the plugins read it.
/// </summary>
internal static class SchemaCheck
{
    public static IReadOnlyList<string> Problems(JsonObject schema, JsonNode? value, string where)
    {
        var problems = new List<string>();
        Check(schema, value, where, problems);
        return problems;
    }

    private static void Check(JsonObject schema, JsonNode? value, string where, List<string> problems)
    {
        if (value is null) return;
        if (schema["enum"] is JsonArray choices)
        {
            if (!choices.Any(choice => JsonNode.DeepEquals(choice, value))) problems.Add($"{where} must be {string.Join(" or ", choices.Select(choice => choice?.ToJsonString()))}, not {value.ToJsonString()}.");
            return;
        }
        switch (schema["type"]?.GetValue<string>())
        {
            case "object":
                if (value is not JsonObject given)
                {
                    problems.Add($"{where} must be an object, not {value.ToJsonString()}.");
                    return;
                }
                var properties = schema["properties"] as JsonObject;
                foreach (var required in (schema["required"] as JsonArray ?? []).Select(name => name!.GetValue<string>()))
                    if (given[required] is null) problems.Add($"{where} needs {required}.");
                foreach (var (name, item) in given)
                {
                    if (properties?[name] is JsonObject property) Check(property, item, $"{where}.{name}", problems);
                    else if (schema["additionalProperties"] is JsonValue additional && additional.GetValueKind() == JsonValueKind.False)
                        problems.Add($"{where} has {name}, which it doesn't take: it takes {(properties is null || properties.Count == 0 ? "nothing" : string.Join(", ", properties.Select(property => property.Key)))}.");
                }
                return;
            case "array":
                if (value is not JsonArray items)
                {
                    problems.Add($"{where} must be a list, not {value.ToJsonString()}.");
                    return;
                }
                if (schema["minItems"] is JsonValue least && items.Count < (int)Amount(least)) problems.Add($"{where} must have at least {(int)Amount(least)} items, not {items.Count}.");
                if (schema["maxItems"] is JsonValue most && items.Count > (int)Amount(most)) problems.Add($"{where} must have at most {(int)Amount(most)} items, not {items.Count}.");
                if (schema["items"] is JsonObject itemSchema)
                    for (var index = 0; index < items.Count; index++) Check(itemSchema, items[index], $"{where}[{index}]", problems);
                return;
            case "string":
                if (value is not JsonValue text || text.GetValueKind() != JsonValueKind.String) problems.Add($"{where} must be text, not {value.ToJsonString()}.");
                return;
            case "boolean":
                if (value is not JsonValue flag || flag.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) problems.Add($"{where} must be true or false, not {value.ToJsonString()}.");
                return;
            case "integer" or "number":
                var whole = schema["type"]!.GetValue<string>() == "integer";
                if (value is not JsonValue number || number.GetValueKind() != JsonValueKind.Number || whole && Amount(number) != Math.Floor(Amount(number)))
                {
                    problems.Add($"{where} must be {(whole ? "a whole number" : "a number")}, not {value.ToJsonString()}.");
                    return;
                }
                var amount = Amount(number);
                if (schema["minimum"] is JsonValue minimum && amount < Amount(minimum)) problems.Add($"{where} must be at least {minimum.ToJsonString()}, not {value.ToJsonString()}.");
                if (schema["exclusiveMinimum"] is JsonValue above && amount <= Amount(above)) problems.Add($"{where} must be above {above.ToJsonString()}, not {value.ToJsonString()}.");
                if (schema["maximum"] is JsonValue maximum && amount > Amount(maximum)) problems.Add($"{where} must be at most {maximum.ToJsonString()}, not {value.ToJsonString()}.");
                return;
        }
    }

    /// <summary>A number of the JSON, however it is held.</summary>
    private static double Amount(JsonValue number) => double.Parse(number.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);
}
