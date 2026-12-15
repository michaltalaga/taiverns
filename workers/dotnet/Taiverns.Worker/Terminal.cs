using System.Globalization;
using System.Threading.Channels;

namespace Taiverns.Worker;

/// <summary>
/// The console the person reads: lines with the time, how far each download is, redrawn in place on a terminal (several at
/// once side by side, on one line) and written every few seconds where the output goes elsewhere, and questions, asked only
/// where someone can answer them.
/// </summary>
/// <param name="inPlace">Whether the output is a terminal, where a line can be drawn again.</param>
/// <param name="canAsk">Whether someone can answer: the input and output are both a terminal.</param>
public sealed class Terminal(TextWriter output, TextReader input, bool inPlace, bool canAsk)
{
    /// <summary>How far in continuation lines start, under the text after the time.</summary>
    private const string Indent = "         ";

    private readonly Lock gate = new();
    private Channel<string>? typed;
    private int drawn;
    private bool asking;
    // The progresses under way, in the order they began, by what each is of (null for one that says not).
    private readonly List<(string? Of, double Fraction, string Text)> shown = [];
    private readonly Dictionary<string, DateTimeOffset> written = [];

    /// <summary>The process's console.</summary>
    public static Terminal Console { get; } = new(System.Console.Out, System.Console.In, !System.Console.IsOutputRedirected, !System.Console.IsInputRedirected && !System.Console.IsOutputRedirected)
    {
        Width = () =>
        {
            try { return System.Console.WindowWidth; }
            catch (Exception error) when (error is IOException or PlatformNotSupportedException) { return 0; }
        },
    };

    public bool CanAsk { get; } = canAsk;

    /// <summary>How often progress is written where it can't be drawn in place.</summary>
    public TimeSpan ProgressEvery { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether another process writes to the console too, as the watched peon does: a progress is then written in lines now and
    /// then, as where the output isn't a terminal, since the other's lines would land in a line drawn in place.
    /// </summary>
    public bool Shared
    {
        get { lock (gate) return shared; }
        set
        {
            lock (gate)
            {
                if (value && drawn > 0) output.WriteLine();
                if (value) drawn = 0;
                shared = value;
            }
        }
    }

    private bool shared;

    /// <summary>How many characters a line holds, where it is drawn in place: a longer progress is cut, since a line that wraps can't be drawn again. 0 where unknown.</summary>
    public Func<int> Width { get; init; } = () => 0;

    /// <summary>Writes a line, after the time; a line break in it starts a line under the text.</summary>
    public void Line(string text)
    {
        lock (gate)
        {
            Clear();
            output.WriteLine($"{DateTimeOffset.Now:HH:mm:ss} {text.Replace("\n", "\n" + Indent, StringComparison.Ordinal)}");
        }
    }

    /// <summary>
    /// Shows how far something is, <paramref name="fraction"/> of the way, with a few words; at the end, a line of its own stays.
    /// <paramref name="of"/> names what it is, where several can go on at once, as two plugins' engines: each is shown by its
    /// name, side by side on one line, and each one's end on a line of its own.
    /// </summary>
    public void Progress(double fraction, string text, bool done = false, string? of = null)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        lock (gate)
        {
            var at = shown.FindIndex(progress => progress.Of == of);
            if (inPlace && !shared)
            {
                // While a question waits for its answer, a progress is kept but not drawn, so that the answer is typed where it was asked.
                if (asking && !done)
                {
                    if (at >= 0) shown[at] = (of, fraction, text);
                    else shown.Add((of, fraction, text));
                    return;
                }
                if (asking) output.WriteLine();
                asking = false;
                if (done)
                {
                    if (at >= 0) shown.RemoveAt(at);
                    Draw(Fit($"{Indent}{Entry(of, fraction, text, 24)}"));
                    output.WriteLine();
                    drawn = 0;
                    if (shown.Count == 0) return;
                }
                else if (at >= 0) shown[at] = (of, fraction, text);
                else shown.Add((of, fraction, text));
                DrawShown();
            }
            else
            {
                var key = of ?? "";
                if (done || !written.TryGetValue(key, out var last) || DateTimeOffset.UtcNow - last >= ProgressEvery)
                {
                    written[key] = DateTimeOffset.UtcNow;
                    output.WriteLine($"{DateTimeOffset.Now:HH:mm:ss} {(of is null ? "" : $"{of}: ")}{Percent(fraction)}, {text}");
                }
                if (done) written.Remove(key);
                if (at >= 0 && done) shown.RemoveAt(at);
                else if (at >= 0) shown[at] = (of, fraction, text);
            }
        }
    }

    /// <summary>
    /// Takes away a progress that stops short of its end, as a download that failed, leaving no line of it: a line drawn in
    /// place goes, and the others under way are drawn again.
    /// </summary>
    public void Drop(string? of = null)
    {
        lock (gate)
        {
            written.Remove(of ?? "");
            var at = shown.FindIndex(progress => progress.Of == of);
            if (at < 0) return;
            shown.RemoveAt(at);
            if (drawn == 0) return;
            if (shown.Count > 0) DrawShown();
            else
            {
                output.Write("\r" + new string(' ', drawn) + "\r");
                drawn = 0;
            }
        }
    }

    // Draws the progresses under way: one with a long bar, several side by side with short ones.
    private void DrawShown() => Draw(Fit(Indent + (shown.Count == 1 ? Entry(shown[0].Of, shown[0].Fraction, shown[0].Text, 24) : string.Join("  |  ", shown.Select(progress => Entry(progress.Of, progress.Fraction, progress.Text, 10))))));

    private static string Percent(double fraction) => $"{(int)Math.Floor(fraction * 100)}%";

    // One progress: its name, if it has one, a bar of so many characters, how far, and its words.
    private static string Entry(string? of, double fraction, string text, int bar) =>
        $"{(of is null ? "" : $"{of} ")}[{new string('#', (int)Math.Round(fraction * bar)).PadRight(bar, '-')}] {Percent(fraction),4}  {text}";

    // Cuts a line to what the terminal holds, short of its last column, where a line wraps.
    private string Fit(string line) => Width() is var width and > 4 && line.Length >= width ? line[..(width - 4)] + "..." : line;

    // Draws the progress line again over the one drawn, wiping what is left of a longer one.
    private void Draw(string line)
    {
        output.Write("\r" + line.PadRight(drawn));
        drawn = line.Length;
    }

    /// <summary>
    /// Asks, and gives the line typed in answer. Lines typed before the question are dropped. Where nothing more can be typed,
    /// it waits until cancelled, as for an answer from elsewhere.
    /// </summary>
    public async Task<string> AskAsync(string question, CancellationToken cancellation)
    {
        if (!CanAsk) throw new InvalidOperationException("Nobody can answer at this console.");
        var lines = Typed();
        while (lines.Reader.TryRead(out _)) { }
        lock (gate)
        {
            Clear();
            output.Write(question);
            asking = true;
        }
        string answer;
        try { answer = await lines.Reader.ReadAsync(cancellation); }
        catch (ChannelClosedException)
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            throw;
        }
        lock (gate) asking = false;
        return answer;
    }

    /// <summary>Ends the line a question or a progress is on, as the worker stops, leaving what it shows.</summary>
    public void EndLine()
    {
        lock (gate)
        {
            if (asking || drawn > 0) output.WriteLine();
            asking = false;
            drawn = 0;
            shown.Clear();
        }
    }

    /// <summary>Clears a progress line drawn, and ends a question's line that is still waiting, before a line is written.</summary>
    private void Clear()
    {
        if (asking) output.WriteLine();
        asking = false;
        if (drawn == 0) return;
        output.Write("\r" + new string(' ', drawn) + "\r");
        drawn = 0;
    }

    /// <summary>The lines typed, read on a thread of their own from the first question on.</summary>
    private Channel<string> Typed()
    {
        lock (gate)
        {
            if (typed is not null) return typed;
            var lines = typed = Channel.CreateUnbounded<string>();
            new Thread(() =>
            {
                try
                {
                    while (input.ReadLine() is { } line) lines.Writer.TryWrite(line);
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException) { }
                lines.Writer.TryComplete();
            }) { IsBackground = true, Name = "taiverns: what is typed" }.Start();
            return lines;
        }
    }
}

/// <summary>How fast a download comes, over its last few seconds; null until two moments apart are known.</summary>
public sealed class Pace(TimeSpan? window = null)
{
    private readonly TimeSpan window = window ?? TimeSpan.FromSeconds(5);
    private readonly Queue<(DateTimeOffset At, long Bytes)> seen = new();

    /// <summary>Notes how many bytes there are at a moment, and gives the bytes a second since the oldest moment kept.</summary>
    public double? Add(DateTimeOffset at, long bytes)
    {
        if (seen.Count > 0 && bytes < seen.Last().Bytes) seen.Clear();
        seen.Enqueue((at, bytes));
        while (seen.Count > 2 && at - seen.Peek().At > window) seen.Dequeue();
        var (from, then) = seen.Peek();
        var seconds = (at - from).TotalSeconds;
        return seconds < 0.5 ? null : (bytes - then) / seconds;
    }

    /// <summary>A download's few words: how much is here, of how much, how fast, and how long is left.</summary>
    public static string Words(long bytes, long size, double? perSecond)
    {
        var pace = perSecond is { } speed && speed > 0 ? $", {Engines.Words.Bytes((long)speed)}/s, {Engines.Words.Duration(TimeSpan.FromSeconds((size - bytes) / speed))} left" : "";
        return string.Create(CultureInfo.InvariantCulture, $"{Engines.Words.Bytes(bytes)} of {Engines.Words.Bytes(size)}{pace}");
    }
}
