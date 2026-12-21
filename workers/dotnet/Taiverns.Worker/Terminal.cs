using System.Globalization;
using System.Text.RegularExpressions;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Taiverns.Worker;

/// <summary>
/// The console the person reads, through Spectre.Console (CONTEXT.md, decision 70): lines with the time, in their tone's
/// colour, each web address in them a link; how far each download is, as bars drawn in place under the lines on a terminal,
/// a row each, and written every few seconds where the output goes elsewhere; and questions, whose answer is picked with the
/// arrow keys, asked only where someone can answer them. Colours and links are written only where the console shows them.
/// </summary>
public sealed partial class Terminal
{
    /// <summary>
    /// Set by a watchdog whose console shows colours, for the peon it starts: the peon's output is a pipe to the watchdog, which
    /// writes it on that console as it comes, so the peon writes its colours and links as if its output were that console.
    /// </summary>
    public const string StyledVariable = "TAIVERNS_STYLED_CONSOLE";

    /// <summary>How far in continuation lines start, under the text after the time.</summary>
    private const string Indent = "         ";

    private static readonly Style TimeStyle = new(Color.Grey);

    /// <summary>A web address in a line of no other colour.</summary>
    private static readonly Color LinkColour = Color.Teal;

    private readonly IAnsiConsole console;
    private readonly bool inPlace;
    private readonly Lock gate = new();
    // The progresses drawn, in the order they began: those under way, and those ended while others go on.
    private readonly List<Shown> shown = [];
    private readonly Dictionary<string, DateTimeOffset> written = [];
    private bool asking;
    private bool closed;
    private Live? live;

    /// <param name="console">Where it writes, and reads the keys a question is answered with.</param>
    /// <param name="canAsk">Whether someone can answer: the input and output are both a terminal.</param>
    public Terminal(IAnsiConsole console, bool canAsk)
    {
        this.console = console;
        inPlace = console.Profile.Capabilities is { Interactive: true, Ansi: true };
        CanAsk = canAsk && inPlace;
    }

    /// <summary>
    /// The process's console: drawn in place where its output is a terminal that understands ANSI codes, and in colour there or
    /// where its watchdog says that the console it writes on shows colours.
    /// </summary>
    public static Terminal Console { get; } = OfProcess();

    private static Terminal OfProcess()
    {
        var styled = Environment.GetEnvironmentVariable(StyledVariable) == "1";
        var redirected = System.Console.IsOutputRedirected;
        return new(AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = styled ? AnsiSupport.Yes : redirected ? AnsiSupport.No : AnsiSupport.Detect,
            ColorSystem = styled ? ColorSystemSupport.Standard : redirected ? ColorSystemSupport.NoColors : ColorSystemSupport.Detect,
            Interactive = redirected ? InteractionSupport.No : InteractionSupport.Yes,
            Out = new AnsiConsoleOutput(System.Console.Out),
        }), !System.Console.IsInputRedirected && !redirected);
    }

    public bool CanAsk { get; }

    /// <summary>
    /// What the environment of a child whose output this console writes as it comes (<see cref="Plain"/>) needs, for the child
    /// to write its lines as this console's are: in colour where this one shows colours.
    /// </summary>
    public IReadOnlyDictionary<string, string> ChildEnvironment => console.Profile.Capabilities is { Ansi: true, ColorSystem: not ColorSystem.NoColors } ? new Dictionary<string, string> { [StyledVariable] = "1" } : new Dictionary<string, string>();

    /// <summary>How often progress is written where it can't be drawn in place.</summary>
    public TimeSpan ProgressEvery { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Writes a line, after the time, in its tone's colour, with each web address in it a link; a line break in it starts a line
    /// under the text. A progress drawn stays under it.
    /// </summary>
    public void Line(string text, Tone tone = Tone.Plain) => Write(Styled(text, tone, timed: true));

    /// <summary>Writes a command's own line, as <see cref="Line"/> does but with no time before it.</summary>
    public void Say(string text, Tone tone = Tone.Plain) => Write(Styled(text, tone, timed: false));

    /// <summary>
    /// Writes a line as it is, with no time before it: one another process wrote, as the watched peon's, which the watchdog
    /// hands on so that the two never write over each other. A progress drawn stays under it.
    /// </summary>
    public void Plain(string text) => Write(Lines.Unstyled(text));

    private void Write(IEnumerable<IEnumerable<Segment>> rows)
    {
        lock (gate) console.Write(new Lines(rows, erase: inPlace));
    }

    // The rows of a line: the time, where it has one, then the text, its continuation lines indented under it.
    private static List<List<Segment>> Styled(string text, Tone tone, bool timed) => text.Split('\n')
        .Select((row, index) => (timed ? [index == 0 ? new Segment($"{DateTimeOffset.Now:HH:mm:ss} ", TimeStyle) : new Segment(Indent)] : new List<Segment>()).Concat(Linked(row, tone)).ToList())
        .ToList();

    // A row's text in its tone's colour, each web address in it a link, in the tone's colour or the links' own. A link isn't
    // underlined here: the terminal marks it, and marks it again under the mouse (Windows Terminal's dashed underline turns
    // solid, and the address shows beside it), which an underline of the link's own would hide.
    private static IEnumerable<Segment> Linked(string row, Tone tone)
    {
        var style = StyleOf(tone);
        var linkStyle = new Style(tone == Tone.Plain ? LinkColour : style.Foreground);
        var from = 0;
        foreach (Match address in WebAddress().Matches(row))
        {
            if (address.Index > from) yield return new Segment(row[from..address.Index], style);
            yield return new Segment(address.Value, linkStyle, new Link(address.Value));
            from = address.Index + address.Length;
        }
        if (from < row.Length) yield return new Segment(row[from..], style);
    }

    private static Style StyleOf(Tone tone) => tone switch
    {
        Tone.Good => new Style(Color.Green),
        Tone.Warning => new Style(Color.Yellow),
        Tone.Error => new Style(Color.Red),
        _ => Style.Plain,
    };

    /// <summary>A web address, without the punctuation of the sentence it ends.</summary>
    [GeneratedRegex(@"https?://\S+?(?=[.,;:!?)]*(?:\s|$))")]
    private static partial Regex WebAddress();

    /// <summary>
    /// Shows how far something is, <paramref name="fraction"/> of the way, with a few words; at the end, a line of it stays.
    /// <paramref name="of"/> names what it is, where several can go on at once, as two plugins' engines: each is a row of its
    /// own, by its name, and those ended stay drawn until the last ends.
    /// </summary>
    public void Progress(double fraction, string text, bool done = false, string? of = null)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        var key = of ?? "";
        lock (gate)
        {
            if (!inPlace || closed)
            {
                if (done || !written.TryGetValue(key, out var last) || DateTimeOffset.UtcNow - last >= ProgressEvery)
                {
                    written[key] = DateTimeOffset.UtcNow;
                    console.Write(new Lines(Styled($"{(of is null ? "" : $"{of}: ")}{Percent(fraction)}, {text}", Tone.Plain, timed: true), erase: false));
                }
                if (done) written.Remove(key);
                return;
            }
            if (shown.Find(progress => progress.Key == key) is not { } progress) shown.Add(progress = new Shown(key, of));
            progress.Fraction = fraction;
            progress.Text = text;
            progress.Done = done;
            // While a question waits for its answer, a progress is kept, and drawn again once it is answered.
            if (!asking) Show();
        }
    }

    /// <summary>
    /// Takes away a progress that stops short of its end, as a download that failed, leaving no line of it; the others go on
    /// being drawn.
    /// </summary>
    public void Drop(string? of = null)
    {
        var key = of ?? "";
        lock (gate)
        {
            written.Remove(key);
            if (shown.Find(progress => progress.Key == key) is not { } progress) return;
            shown.Remove(progress);
            live?.Remove(progress);
            if (!asking) Show();
        }
    }

    // Draws the progresses in place, in a live display started for them, and ends it once each has ended, leaving them drawn,
    // or with nothing left of it where none is left.
    private void Show()
    {
        if (shown.Count == 0)
        {
            EndLive(clear: true);
            return;
        }
        live ??= new Live(console);
        foreach (var progress in shown) live.Update(progress);
        if (!shown.TrueForAll(progress => progress.Done)) return;
        EndLive(clear: false);
        shown.Clear();
    }

    private void EndLive(bool clear)
    {
        live?.End(clear);
        live = null;
    }

    private static string Percent(double fraction) => $"{(int)Math.Floor(fraction * 100)}%";

    /// <summary>
    /// Asks, and gives the index of the option picked, with the arrow keys and Enter, from the first one on. The question and
    /// the answer stay, a line each. A progress drawn waits for the answer, and is drawn again under it. Cancelled, as when
    /// answered elsewhere, the question stays as it was drawn.
    /// </summary>
    public async Task<int> ChooseAsync(string question, IReadOnlyList<MenuOption> options, CancellationToken cancellation)
    {
        if (!CanAsk) throw new InvalidOperationException("Nobody can answer at this console.");
        lock (gate)
        {
            EndLive(clear: true);
            asking = true;
        }
        try
        {
            var prompt = new SelectionPrompt<int>()
                .Title(Markup.Escape(question))
                .AddChoices(Enumerable.Range(0, options.Count))
                .UseConverter(index => Markup.Escape(options[index].Text));
            var picked = await prompt.ShowAsync(console, cancellation);
            lock (gate) console.Write(new Lines(Lines.Unstyled($"{question}\n  {options[picked].Text}"), erase: true));
            return picked;
        }
        catch (OperationCanceledException)
        {
            // The prompt leaves its last row open and the cursor hidden.
            lock (gate)
            {
                console.WriteLine();
                console.Cursor.Show(true);
            }
            throw;
        }
        finally
        {
            lock (gate)
            {
                asking = false;
                Show();
            }
        }
    }

    /// <summary>Asks a yes or no, yes first: true for yes.</summary>
    public async Task<bool> YesAsync(string question, string yes, string no, CancellationToken cancellation) => await ChooseAsync(question, [new(yes), new(no)], cancellation) == 0;

    /// <summary>Ends the progresses drawn, as the worker stops, leaving what they show.</summary>
    public void EndLine()
    {
        lock (gate)
        {
            EndLive(clear: false);
            shown.Clear();
        }
    }

    /// <summary>
    /// Ends the progresses drawn for good, as the command ends, so that the console's cursor is shown again: a progress that
    /// comes after, from a download still under way, is written as a line.
    /// </summary>
    public void Close()
    {
        lock (gate)
        {
            closed = true;
            EndLive(clear: false);
            shown.Clear();
        }
    }

    // A progress drawn: what it is of, how far it is, its words, and whether it has ended. It is known by itself.
    private sealed class Shown(string key, string? of)
    {
        public string Key { get; } = key;
        public string? Of { get; } = of;
        public double Fraction { get; set; }
        public string Text { get; set; } = "";
        public bool Done { get; set; }
    }

    // Spectre.Console's live display of progresses, from the first drawn to its end: a row for each, with its name, its bar,
    // how far it is, and its words. It runs in a task of its own, as long as it is not ended.
    private sealed class Live
    {
        private readonly Progress progress;
        private readonly TaskCompletionSource ending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task running;
        private readonly ProgressContext context;
        private readonly Dictionary<Shown, ProgressTask> tasks = [];
        private readonly WordsColumn words = new();

        public Live(IAnsiConsole console)
        {
            progress = new Progress(console) { AutoClear = false, ExcludeVerticalPadding = true }
                .Columns(new TaskDescriptionColumn { Alignment = Justify.Left }, new ProgressBarColumn { Width = 30 }, new PercentageColumn(), words);
            var started = new TaskCompletionSource<ProgressContext>(TaskCreationOptions.RunContinuationsAsynchronously);
            running = Task.Run(() => progress.StartAsync(async context =>
            {
                started.SetResult(context);
                await ending.Task;
            }));
            // A display that couldn't start says why.
            if (Task.WaitAny(started.Task, running) == 1) running.GetAwaiter().GetResult();
            context = started.Task.Result;
        }

        public void Update(Shown shown)
        {
            if (!tasks.TryGetValue(shown, out var task)) tasks[shown] = task = context.AddTask(Markup.Escape(shown.Of ?? ""), new ProgressTaskSettings { MaxValue = 1 });
            words.Set(task, shown.Text);
            task.Value = shown.Fraction;
            if (shown.Done && task.StopTime is null)
            {
                task.Value = 1;
                task.StopTask();
            }
        }

        public void Remove(Shown shown)
        {
            if (tasks.Remove(shown, out var task)) context.RemoveTask(task);
        }

        /// <summary>Ends the display, leaving its last drawing, or wiping it where <paramref name="clear"/> says so.</summary>
        public void End(bool clear)
        {
            progress.AutoClear = clear;
            ending.TrySetResult();
            running.GetAwaiter().GetResult();
        }
    }

    // A progress's words, as its row's last column.
    private sealed class WordsColumn : ProgressColumn
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<ProgressTask, string> words = new();

        protected override bool NoWrap => true;

        public void Set(ProgressTask task, string text) => words[task] = text;

        public override IRenderable Render(RenderOptions options, ProgressTask task, TimeSpan deltaTime) => new Text(words.GetValueOrDefault(task, "")) { Overflow = Overflow.Ellipsis };
    }

    // Rows written as they are, never wrapped to the console's width; where it draws in place, each wipes what is left of the
    // row it is written on, as of a progress drawn there before.
    private sealed class Lines(IEnumerable<IEnumerable<Segment>> rows, bool erase) : IRenderable
    {
        /// <summary>The rows of a text, as it is: any ANSI codes in it are written as they are.</summary>
        public static IEnumerable<IEnumerable<Segment>> Unstyled(string text) => text.Split('\n').Select(row => new[] { new Segment(row) });

        public Measurement Measure(RenderOptions options, int maxWidth) => new(0, maxWidth);

        public IEnumerable<Segment> Render(RenderOptions options, int maxWidth)
        {
            foreach (var row in rows)
            {
                foreach (var segment in row) yield return segment;
                if (erase) yield return Segment.Control("\u001b[K");
                yield return Segment.LineBreak;
            }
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
