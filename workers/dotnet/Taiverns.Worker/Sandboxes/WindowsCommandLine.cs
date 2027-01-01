using System.Text;

namespace Taiverns.Worker.Sandboxes;

/// <summary>How a program on Windows is told its arguments: in one line, which it splits itself.</summary>
internal static class WindowsCommandLine
{
    /// <summary>The arguments as one line, which a program splits again as Windows' own rules have it: a quote, and the backslashes before one, are escaped.</summary>
    public static string Of(IEnumerable<string> arguments)
    {
        var line = new StringBuilder();
        foreach (var argument in arguments)
        {
            if (line.Length > 0) line.Append(' ');
            if (argument.Length > 0 && !argument.AsSpan().ContainsAny(" \t\"")) { line.Append(argument); continue; }
            line.Append('"');
            var backslashes = 0;
            foreach (var character in argument)
            {
                if (character == '"') line.Append('\\', backslashes + 1);
                backslashes = character == '\\' ? backslashes + 1 : 0;
                line.Append(character);
            }
            line.Append('\\', backslashes).Append('"');
        }
        return line.ToString();
    }
}
