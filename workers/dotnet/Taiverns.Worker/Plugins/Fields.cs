using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taiverns.Worker.Plugins;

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

    /// <summary>A list of <paramref name="count"/> numbers, each from <paramref name="min"/> to <paramref name="max"/>, such as a colour's three channels.</summary>
    public static double[]? Numbers(JsonObject fields, string key, string what, int count, double min, double max)
    {
        if (!fields.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is not JsonArray items || items.Count != count || items.Any(item => item is not JsonValue value || value.GetValueKind() != JsonValueKind.Number)) throw Invalid($"{key} in {what} must be a list of {count} numbers.");
        var numbers = items.Select(item => double.Parse(item!.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
        return numbers.All(number => number >= min && number <= max) ? numbers : throw Invalid($"{key} in {what} must be {count} numbers, each from {min} to {max}, not [{string.Join(", ", numbers.Select(number => number.ToString(CultureInfo.InvariantCulture)))}].");
    }

    /// <summary>A list of whole numbers, from one to <paramref name="most"/> of them, each from <paramref name="min"/> to <paramref name="max"/>.</summary>
    public static int[]? Wholes(JsonObject fields, string key, string what, int most, int min, int max)
    {
        if (!fields.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is not JsonArray items || items.Count == 0 || items.Count > most || items.Any(item => item is not JsonValue value || value.GetValueKind() != JsonValueKind.Number || !long.TryParse(item.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)))
            throw Invalid($"{key} in {what} must be a list of 1 to {most} whole numbers.");
        var numbers = items.Select(item => long.Parse(item!.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)).ToArray();
        return numbers.All(number => number >= min && number <= max) ? [.. numbers.Select(number => (int)number)] : throw Invalid($"{key} in {what} must be whole numbers, each from {min} to {max}, not [{string.Join(", ", numbers)}].");
    }

    /// <summary>A list of strings, from one to <paramref name="most"/> of them, none empty.</summary>
    public static string[]? Texts(JsonObject fields, string key, string what, int most)
    {
        if (!fields.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is not JsonArray items || items.Count == 0 || items.Count > most || items.Any(item => item is not JsonValue value || value.GetValueKind() != JsonValueKind.String || value.GetValue<string>().Length == 0))
            throw Invalid($"{key} in {what} must be a list of 1 to {most} strings, none empty.");
        return [.. items.Select(item => item!.GetValue<string>())];
    }

    /// <summary>One of a few words, each standing for a value: <paramref name="choices"/>.</summary>
    public static T? Choice<T>(JsonObject fields, string key, string what, params (string Name, T Value)[] choices) where T : struct
    {
        if (Text(fields, key, what) is not { } text) return null;
        foreach (var (name, value) in choices) if (name == text) return value;
        throw Invalid($"{key} in {what} must be {string.Join(" or ", choices.Select(choice => choice.Name))}, not {text}.");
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

/// <summary>
/// A todo's settings over its model version's defaults: each setting read from the todo's input where it gives it, else
/// from the defaults, so that a todo may give any setting over its version's.
/// </summary>
internal sealed class Layered(JsonObject given, JsonObject defaults, string givenWhat, string defaultsWhat)
{
    public T Either<T>(string key, Func<JsonObject, string, T> read) => given.ContainsKey(key) ? read(given, givenWhat) : read(defaults, defaultsWhat);

    /// <summary>Which gives <paramref name="key"/>, the todo's input first; null when neither does.</summary>
    public string? Where(string key) => given[key] is not null ? givenWhat : defaults[key] is not null ? defaultsWhat : null;
}
