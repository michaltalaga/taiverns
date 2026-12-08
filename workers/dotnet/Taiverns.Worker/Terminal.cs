using System.Globalization;
using System.Threading.Channels;

namespace Taiverns.Worker;

/// <summary>
/// The console the person reads: lines with the time, how far a download is, redrawn in place on a terminal and written
/// every few seconds where the output goes elsewhere, and questions, asked only where someone can answer them.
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
    private DateTimeOffset written = DateTimeOffset.MinValue;

    /// <summary>The process's console.</summary>
    public static Terminal Console { get; } = new(System.Console.Out, System.Console.In, !System.Console.IsOutputRedirected, !System.Console.IsInputRedirected && !System.Console.IsOutputRedirected);

    public bool CanAsk { get; } = canAsk;

    /// <summary>How often progress is written where it can't be drawn in place.</summary>
    public TimeSpan ProgressEvery { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Writes a line, after the time; a line break in it starts a line under the text.</summary>
    public void Line(string text)
    {
        lock (gate)
        {
            Clear();
            output.WriteLine($"{DateTimeOffset.Now:HH:mm:ss} {text.Replace("\n", "\n" + Indent, StringComparison.Ordinal)}");
        }
    }

    /// <summary>Shows how far something is, <paramref name="fraction"/> of the way, with a few words; at the end, a line of its own stays.</summary>
    public void Progress(double fraction, string text, bool done = false)
    {
        var percent = $"{(int)Math.Floor(Math.Clamp(fraction, 0, 1) * 100)}%";
        lock (gate)
        {
            if (inPlace)
            {
                var bar = new string('#', (int)Math.Round(Math.Clamp(fraction, 0, 1) * 24)).PadRight(24, '-');
                var line = $"{Indent}[{bar}] {percent,4}  {text}";
                if (asking) output.WriteLine();
                asking = false;
                output.Write("\r" + line.PadRight(drawn));
                drawn = done ? 0 : line.Length;
                if (done) output.WriteLine();
            }
            else if (done || DateTimeOffset.UtcNow - written >= ProgressEvery)
            {
                written = DateTimeOffset.UtcNow;
                output.WriteLine($"{DateTimeOffset.Now:HH:mm:ss} {percent}, {text}");
            }
        }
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
