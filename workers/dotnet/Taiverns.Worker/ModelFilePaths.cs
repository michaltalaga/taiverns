using System.Text.RegularExpressions;

namespace Taiverns.Worker;

/// <summary>
/// The paths of a model version's files in its folder (CONTEXT.md, decision 54), checked with the server's rules
/// (server/shared/src/model-file-paths.ts) before the peon writes where they say: "/" between folders and nothing else, no
/// "." or ".." among them, none of the characters Windows refuses, no part Windows would change (one ending in a dot or a
/// space) or reserves (CON, NUL, COM1…), and no two the same but for case, nor a file where another path has a folder.
/// </summary>
public static partial class ModelFilePaths
{
    /// <summary>The longest a file's path may be, in characters.</summary>
    public const int MaxLength = 255;

    /// <summary>What is wrong with a file's path, in plain words, or null when there is nothing.</summary>
    public static string? Problem(string path)
    {
        if (path.Length == 0) return "it is empty";
        if (path.Length > MaxLength) return $"it is {path.Length} characters long, over {MaxLength}";
        if (path.StartsWith('/')) return "it starts with /, outside the model's folder";
        foreach (var part in path.Split('/'))
        {
            if (part.Length == 0) return "it has an empty part between two /";
            if (part is "." or "..") return "it has . or .. in it, which could leave the model's folder";
            if (part.Any(character => character < 0x20 || character == 0x7f || "\\:*?\"<>|".Contains(character))) return "it has a character Windows refuses, or a \\";
            if (part.EndsWith('.') || part.EndsWith(' ')) return $"\"{part}\" ends with a dot or a space, which Windows drops";
            if (Reserved().IsMatch(part)) return $"Windows keeps \"{part}\" for a device";
        }
        return null;
    }

    /// <summary>What is wrong with each of a version's paths, in their order, or null for each with nothing.</summary>
    public static IReadOnlyList<string?> Problems(IReadOnlyList<string> paths)
    {
        var first = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < paths.Count; index++)
        {
            first.TryAdd(paths[index], index);
            var parts = paths[index].Split('/');
            for (var end = 1; end < parts.Length; end++) folders.Add(string.Join('/', parts[..end]));
        }
        return paths.Select((path, index) => Problem(path) ?? (first[path] != index ? "another file has this path too, or one the same but for case" : folders.Contains(path) ? "another file's path has a folder by this name" : null)).ToList();
    }

    [GeneratedRegex(@"^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])(\..*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Reserved();
}
