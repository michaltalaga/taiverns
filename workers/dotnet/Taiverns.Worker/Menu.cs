using System.Globalization;

namespace Taiverns.Worker;

/// <summary>An answer offered at the terminal: its words, and a name that picks it too, as a build's name does.</summary>
public sealed record MenuOption(string Text, string? Name = null);

/// <summary>
/// A question at the terminal with numbered answers, one to a line. Enter, or y, picks the first; n picks the one that says
/// no, where there is one; a number or an option's name picks that one.
/// </summary>
public static class Menu
{
    /// <summary>Asks until an answer picks an option, and gives its index. <paramref name="no"/>: the index of the option n picks.</summary>
    public static async Task<int> AskAsync(Func<string, CancellationToken, Task<string>> ask, string question, IReadOnlyList<MenuOption> options, CancellationToken cancellation, int? no = null)
    {
        var text = Text(question, options);
        while (true)
        {
            if (Pick(await ask(text, cancellation), options, no) is { } picked) return picked;
            text = $"Answer with a number from 1 to {options.Count}, or press Enter for 1: ";
        }
    }

    /// <summary>The question, its options numbered from 1 under it, and the line the answer is typed on.</summary>
    public static string Text(string question, IReadOnlyList<MenuOption> options) =>
        $"{question}\n{string.Concat(options.Select((option, index) => $"  {index + 1}. {option.Text}\n"))}Your choice [1]: ";

    /// <summary>The index of the option an answer picks, or null where it picks none.</summary>
    public static int? Pick(string answer, IReadOnlyList<MenuOption> options, int? no = null)
    {
        var said = answer.Trim().ToLowerInvariant();
        if (said is "" or "y" or "yes") return 0;
        if (said is "n" or "no") return no;
        if (int.TryParse(said, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return number >= 1 && number <= options.Count ? number - 1 : null;
        var named = options.Select((option, index) => (option, index)).FirstOrDefault(pair => pair.option.Name is { } name && string.Equals(name, said, StringComparison.OrdinalIgnoreCase));
        return named.option is null ? null : named.index;
    }
}
