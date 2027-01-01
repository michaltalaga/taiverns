using System.Globalization;
using System.Text.RegularExpressions;

namespace Taiverns.Worker.Plugins.LlamaCpp;

/// <summary>
/// Something a script has said, by one call of the model's: the line of the script it is on, from 1, how it is said where the
/// script directs it, and the seconds of silence before it, null for the natural gap between two lines.
/// </summary>
internal sealed record ScriptLine(int Number, string Text, string? Direction = null, double? Pause = null);

/// <summary>
/// A script as read (CONTEXT.md, decision 90): a line for each thing said, which may begin with a direction in parentheses,
/// <c>(whispering, afraid) They're coming.</c>, and pauses, <c>[pause 1.5s]</c>, on lines of their own or within one.
/// <paramref name="End"/> is the silence after the last line, in seconds.
/// </summary>
internal sealed partial record Script(IReadOnlyList<ScriptLine> Lines, double End)
{
    /// <summary>The longest text the model is given at once: some 30 seconds of speech, beyond which it grows unsteady.</summary>
    public const int MostLineLength = 500;

    public const int MostLines = 200;

    public const double MostPauseSeconds = 10;

    /// <summary>Reads a script. What looks like a tag and isn't one fails, with its line, rather than being read aloud.</summary>
    public static Script Read(string text)
    {
        var lines = new List<ScriptLine>();
        double? pause = null;
        foreach (var (index, line) in text.Split('\n').Index())
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var number = index + 1;
            var (direction, rest) = Directed(line.Trim(), number);
            var (saidBefore, at, paused) = (lines.Count, 0, false);
            foreach (Match tag in Tag().Matches(rest))
            {
                Say(rest[at..tag.Index]);
                pause = (pause ?? 0) + Seconds(tag.Value, number);
                if (pause > MostPauseSeconds) throw Wrong(number, $"makes a pause of {pause} seconds, and {MostPauseSeconds} is the most.");
                (at, paused) = (tag.Index + tag.Length, true);
            }
            Say(rest[at..]);
            if (lines.Count == saidBefore && (direction is not null || !paused)) throw Wrong(number, $"has nothing to say: {line.Trim()}");

            void Say(string part)
            {
                part = part.Trim();
                if (part.AsSpan().ContainsAny('[', ']')) throw Wrong(number, "has a square bracket without its pair; they are for pauses alone, such as [pause 1.5s].");
                if (part.Length > MostLineLength) throw Wrong(number, $"has {part.Length} characters, and {MostLineLength} is the most: break it where a sentence ends.");
                // Between two pauses, or after the last, punctuation may be left alone.
                if (!part.Any(char.IsLetterOrDigit)) return;
                lines.Add(new ScriptLine(number, part, direction, pause));
                pause = null;
            }
        }
        if (lines.Count == 0) throw Fields.Invalid("The script has nothing to say.");
        return lines.Count <= MostLines ? new Script(lines, pause ?? 0) : throw Fields.Invalid($"The script has {lines.Count} lines, and a todo takes {MostLines} at most: split it into several todos.");
    }

    /// <summary>A line's direction, without its parentheses, and what follows it.</summary>
    private static (string? Direction, string Spoken) Directed(string line, int number)
    {
        if (line[0] != '(') return (null, line);
        var end = line.IndexOf(')', StringComparison.Ordinal);
        if (end < 0) throw Wrong(number, "begins a direction with ( and never ends it with ).");
        var direction = line[1..end].Trim();
        return (direction.Length > 0 ? direction : null, line[(end + 1)..]);
    }

    private static double Seconds(string tag, int number) => PauseTag().Match(tag) is { Success: true } pause
        ? double.Parse(pause.Groups[1].Value, CultureInfo.InvariantCulture)
        : throw Wrong(number, $"has {tag}, and the only tag is a pause, such as [pause 1.5s].");

    private static PluginException Wrong(int line, string why) => Fields.Invalid($"Line {line} of the script {why}");

    [GeneratedRegex(@"\[[^\[\]]*\]")]
    private static partial Regex Tag();

    [GeneratedRegex(@"^\[\s*pause\s+(\d{1,4}(?:\.\d{1,4})?)\s*s\s*\]$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PauseTag();
}
