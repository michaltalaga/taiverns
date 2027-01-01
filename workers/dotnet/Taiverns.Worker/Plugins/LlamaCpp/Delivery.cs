using System.Text.RegularExpressions;

namespace Taiverns.Worker.Plugins.LlamaCpp;

/// <summary>
/// How loud a line is in the recording. The model makes every line about as loud, a shout as a whisper, and sometimes the
/// whisper louder, so the line's direction says it instead: words for shouting make it louder than the rest, and words for
/// whispering quieter. A direction with both, or neither, leaves it as the rest.
/// </summary>
internal static partial class Delivery
{
    /// <summary>In LUFS: what broadcasters keep speech at (EBU R 128), and how far a shout and a whisper are from it.</summary>
    public const double Spoken = -23, Shouted = Spoken + 6, Whispered = Spoken - 6;

    public static double LoudnessOf(string? direction)
    {
        var (loud, quiet) = direction is null ? (false, false) : (LoudWords().IsMatch(direction), QuietWords().IsMatch(direction));
        return loud == quiet ? Spoken : loud ? Shouted : Whispered;
    }

    [GeneratedRegex(@"\b(shout|scream|yell|roar|bellow|loud)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LoudWords();

    [GeneratedRegex(@"\b(whisper|murmur|mutter|mumbl|hush|quiet|soft|under (his|her|their) breath)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuietWords();
}
