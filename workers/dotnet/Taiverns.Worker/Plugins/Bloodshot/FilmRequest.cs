using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taiverns.Worker.Plugins.Bloodshot;

/// <summary>
/// One film asked for, a todo's input: which film, its picture's size in pixels and how many of them make one of its points, its frames a second, and the part of it, from a frame up to
/// another that isn't in it. What it doesn't give is the film's own choice. <see cref="Version"/>: the Bloodshot it was written for.
/// </summary>
internal sealed partial record FilmRequest(string Film, int? Width, int? Height, int? Scale, int? Fps, int? From, int? To, string? Version)
{
    /// <summary>The widest and highest picture: 8K.</summary>
    private const int MostPixels = 8192;

    private const int LeastPixels = 16, MostScale = 2, MostFps = 240;

    private const string What = "the todo's input";

    /// <summary>The keys of a todo's input.</summary>
    public static IReadOnlySet<string> InputKeys { get; } = new HashSet<string> { "film", "width", "height", "scale", "fps", "from", "to", "bloodshot" };

    public static FilmRequest Parse(JsonNode? input)
    {
        var given = Fields.Of(input, What, InputKeys);
        var film = Fields.Text(given, "film", What);
        // It goes on a command line, and is a name in Blood: never an option, or a path.
        if (film is null || !Name().IsMatch(film)) throw Fields.Invalid("The todo's input needs a film: its short name, as in its file's namespace bloodshot.<film>, such as celadon.");
        var request = new FilmRequest(film,
            Fields.Whole(given, "width", What, LeastPixels, MostPixels),
            Fields.Whole(given, "height", What, LeastPixels, MostPixels),
            Fields.Whole(given, "scale", What, 1, MostScale),
            Fields.Whole(given, "fps", What, 1, MostFps),
            Fields.Whole(given, "from", What, 0, int.MaxValue),
            Fields.Whole(given, "to", What, 1, int.MaxValue),
            Fields.Text(given, "bloodshot", What));
        if (request.Width is null != request.Height is null) throw Fields.Invalid("The todo's input needs both width and height, or neither.");
        if (request.Width % 2 == 1 || request.Height % 2 == 1) throw Fields.Invalid("width and height in the todo's input must be even: an MP4's picture is.");
        if (request.To <= (request.From ?? 0)) throw Fields.Invalid("to in the todo's input must be after from.");
        return request;
    }

    /// <summary>What the film's program is told, for a film at <paramref name="output"/>, as it sees that path.</summary>
    public IReadOnlyList<string> Arguments(string output)
    {
        List<string> arguments = ["--render", output, "--backend", "ffmpeg"];
        if (Width is { } width && Height is { } height) arguments.AddRange(["--size", Invariant($"{width}x{height}")]);
        if (Scale is { } scale) arguments.AddRange(["--scale", Invariant($"{scale}")]);
        if (Fps is { } fps) arguments.AddRange(["--fps", Invariant($"{fps}")]);
        if (From is { } from) arguments.AddRange(["--from", Invariant($"f{from}")]);
        if (To is { } to) arguments.AddRange(["--to", Invariant($"f{to}")]);
        return arguments;
    }

    /// <summary>What the todo's output document keeps to make the film again, on <paramref name="version"/> of Bloodshot.</summary>
    public JsonObject Parameters(string version)
    {
        var parameters = new JsonObject { ["film"] = Film, ["bloodshot"] = version };
        foreach (var (key, value) in ((string, int?)[])[("width", Width), ("height", Height), ("scale", Scale), ("fps", Fps), ("from", From), ("to", To)]) if (value is { } given) parameters[key] = given;
        return parameters;
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex("^[a-z][a-z0-9_]{0,63}$")]
    private static partial Regex Name();
}

/// <summary>What a film's program says as it renders: how many of its frames are done, and at the end, what it made.</summary>
internal static partial class FilmLines
{
    /// <summary>The frames done, and how many there are, in a line such as <c>render: frame 15/120 (12%, ~6.1 fps, 2440 ms)</c>; null for another line.</summary>
    public static (int Done, int All)? Progress(string line) => ProgressLine().Match(line) is { Success: true } match ? (Number(match.Groups[1]), Number(match.Groups[2])) : null;

    /// <summary>The film made, in a line such as <c>rendered: film.mp4 (1920x1080 @ 60fps, 120 frames [0..120) in …</c>; null for another line.</summary>
    public static MadeFilm? Made(string line) => MadeLine().Match(line) is { Success: true } match
        ? new(Number(match.Groups[1]), Number(match.Groups[2]), double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture), Number(match.Groups[4]))
        : null;

    /// <summary>Whether a line is what a film's program says first as it crashes, such as <c>blood crash: exception 0xC0000005</c>; the calls it was in follow.</summary>
    public static bool Crash(string line) => line.StartsWith("blood crash: ", StringComparison.Ordinal);

    /// <summary>Whether a line is one of the calls a program was in as it ended, such as <c>#20 driver.dll+0x1f34ea (0x7ffec98434ea)</c>, and the library it names, if any.</summary>
    public static bool Call(string line, out string? library)
    {
        var match = CallLine().Match(line);
        library = match.Groups[1] is { Success: true } named ? named.Value : null;
        return match.Success;
    }

    private static int Number(Group digits) => int.Parse(digits.Value, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^render: frame (\d{1,9})/(\d{1,9}) ")]
    private static partial Regex ProgressLine();

    [GeneratedRegex(@"^rendered: .* \((\d{1,9})x(\d{1,9}) @ (\d{1,9}(?:\.\d{1,9})?) ?fps, (\d{1,9}) frames")]
    private static partial Regex MadeLine();

    [GeneratedRegex(@"^\s*#\d{1,4} (?:([\w.-]{1,80}\.(?:dll|so[\d.]*))\+0x)?", RegexOptions.IgnoreCase)]
    private static partial Regex CallLine();
}

/// <summary>A film made: its picture's size, its frames a second, and how many frames it has.</summary>
internal sealed record MadeFilm(int Width, int Height, double Fps, int Frames)
{
    public double Seconds => Fps > 0 ? Frames / Fps : 0;
}

/// <summary>
/// One run of a film's program: how it ended, its last lines without the calls it was in, the libraries those calls name, the innermost
/// first, and the film, where it made one.
/// </summary>
internal sealed record FilmRun(int ExitCode, bool Crashed, IReadOnlyList<string> Said, IReadOnlyList<string> Libraries, MadeFilm? Film)
{
    /// <summary>Where it crashed, to follow "crashed": nothing where the program doesn't say.</summary>
    public string Where => Libraries.Count > 0 ? $" in {string.Join(", called by ", Libraries)}" : "";
}
