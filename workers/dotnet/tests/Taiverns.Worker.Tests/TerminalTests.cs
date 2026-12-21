using System.Text.RegularExpressions;
using System.Threading.Channels;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Taiverns.Worker.Tests;

public sealed partial class TerminalTests
{
    /// <summary>
    /// A console as the terminal sees one: a terminal that draws in place, or output that goes elsewhere. What is written goes
    /// to <see cref="Output"/>, and the keys pressed come from the test.
    /// </summary>
    private sealed class Screen : IAnsiConsole
    {
        private readonly IAnsiConsole console;

        /// <param name="colours">Whether it shows colours, as a terminal that draws in place can.</param>
        public Screen(bool inPlace, int width = 100, bool colours = false)
        {
            console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = inPlace ? AnsiSupport.Yes : AnsiSupport.No,
                Interactive = inPlace ? InteractionSupport.Yes : InteractionSupport.No,
                ColorSystem = colours ? ColorSystemSupport.Standard : ColorSystemSupport.NoColors,
                Out = new AnsiConsoleOutput(Output),
                // Spectre.Console takes a console in a CI, as GitHub's, for one that can't draw in place or be answered at;
                // this one is what the test says it is, wherever the tests run.
                Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            });
            console.Profile.Width = width;
            console.Profile.Height = 30;
        }

        public StringWriter Output { get; } = new();

        public Keys Keys { get; } = new();

        public string Text
        {
            get { lock (Output) return Output.ToString(); }
        }

        public Profile Profile => console.Profile;
        public IAnsiConsoleCursor Cursor => console.Cursor;
        public IAnsiConsoleInput Input => Keys;
        public IExclusivityMode ExclusivityMode => console.ExclusivityMode;
        public RenderPipeline Pipeline => console.Pipeline;
        public void Clear(bool home) => console.Clear(home);
        public void Write(IRenderable renderable)
        {
            lock (Output) console.Write(renderable);
        }
        public void WriteAnsi(Action<AnsiWriter> action)
        {
            lock (Output) console.WriteAnsi(action);
        }
    }

    /// <summary>The keys pressed, in turn; one read waits for the next.</summary>
    private sealed class Keys : IAnsiConsoleInput
    {
        private readonly Channel<ConsoleKeyInfo> pressed = Channel.CreateUnbounded<ConsoleKeyInfo>();

        public void Press(ConsoleKey key) => pressed.Writer.TryWrite(new ConsoleKeyInfo(key == ConsoleKey.Enter ? '\r' : '\0', key, false, false, false));

        public bool IsKeyAvailable() => pressed.Reader.Count > 0;

        public ConsoleKeyInfo? ReadKey(bool intercept) => ReadKeyAsync(intercept, CancellationToken.None).GetAwaiter().GetResult();

        public async Task<ConsoleKeyInfo?> ReadKeyAsync(bool intercept, CancellationToken cancellationToken) => await pressed.Reader.ReadAsync(cancellationToken);
    }

    private static readonly IReadOnlyList<MenuOption> Options = [new("the first"), new("the second"), new("the third")];

    // Waits for what the console shows to come true: a live display draws on a timer of its own.
    private static async Task Until(Func<bool> shown)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!shown()) await Task.Delay(10, timeout.Token);
    }

    // The rows written, without the ANSI codes that move the cursor, wipe a row, colour or link.
    private static IEnumerable<string> Rows(string text) => Ansi().Replace(Link().Replace(text, ""), "").Split('\r', '\n');

    [GeneratedRegex(@"\u001b\[[0-9;?]*[A-Za-z]")]
    private static partial Regex Ansi();

    // The start or the end of a link, with what it links to.
    [GeneratedRegex(@"\u001b\]8;[^;]*;([^\u001b]*)\u001b\\")]
    private static partial Regex Link();

    // What each link written links to.
    private static List<string> LinkTargets(string text) => Link().Matches(text).Select(link => link.Groups[1].Value).Where(target => target.Length > 0).ToList();

    // The colour a line's words are written in, on a console that shows colours: the code just before them, unless it only
    // ends the time's; null for none.
    private static string? ColourOfWords(Tone tone)
    {
        var screen = new Screen(inPlace: true, colours: true);
        new Terminal(screen, canAsk: false).Line("the words", tone);
        var words = Regex.Match(screen.Text, @"(\u001b\[[0-9;]*m)?the words");
        return words.Groups[1].Success && words.Groups[1].Value != "\u001b[0m" ? words.Groups[1].Value : null;
    }

    // The code a colour is written as on such a console.
    private static string CodeOf(Color colour)
    {
        var screen = new Screen(inPlace: true, colours: true);
        screen.Write(new Text("x", new Style(colour)));
        return Regex.Match(screen.Text, @"\u001b\[[0-9;]*m").Value;
    }

    [Fact]
    public void Where_the_output_isnt_a_terminal_progress_comes_now_and_then_and_at_the_end()
    {
        var screen = new Screen(inPlace: false);
        var terminal = new Terminal(screen, canAsk: false) { ProgressEvery = TimeSpan.FromHours(1) };

        terminal.Progress(0.1, "a tenth");
        terminal.Progress(0.2, "a fifth");
        terminal.Progress(1, "all", done: true);

        Assert.Equal(2, screen.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void Where_the_output_isnt_a_terminal_each_progress_comes_by_its_name_on_its_own_time()
    {
        var screen = new Screen(inPlace: false);
        var terminal = new Terminal(screen, canAsk: false) { ProgressEvery = TimeSpan.FromHours(1) };

        terminal.Progress(0.1, "a tenth", of: "first");
        terminal.Progress(0.1, "a tenth", of: "second");
        terminal.Progress(0.2, "a fifth", of: "first");

        var lines = screen.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Contains("first", lines[0], StringComparison.Ordinal);
        Assert.Contains("second", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void A_plain_line_is_written_as_it_came_however_long()
    {
        var screen = new Screen(inPlace: false, width: 40);
        var terminal = new Terminal(screen, canAsk: false);
        var line = string.Join(" ", Enumerable.Repeat("a word of the peon's", 10));

        terminal.Plain(line);

        Assert.Equal(line + Environment.NewLine, screen.Text);
    }

    [Fact]
    public void Progresses_at_once_are_drawn_a_row_each_and_stay_drawn_once_the_last_has_ended()
    {
        var screen = new Screen(inPlace: true);
        var terminal = new Terminal(screen, canAsk: false);

        terminal.Progress(0.2, "a fifth", of: "first");
        terminal.Progress(0.5, "half", of: "second");
        terminal.Progress(1, "all", done: true, of: "first");
        terminal.Progress(1, "all", done: true, of: "second");
        var ended = screen.Text.Length;
        terminal.Line("a line");

        var rows = Rows(screen.Text[..ended]).Where(row => row.Trim().Length > 0).ToList();
        Assert.Contains("first", rows[^2], StringComparison.Ordinal);
        Assert.Contains("second", rows[^1], StringComparison.Ordinal);
        Assert.DoesNotContain("first", screen.Text[ended..], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_line_written_during_progress_comes_above_it_and_the_progress_is_drawn_again_under_it()
    {
        var screen = new Screen(inPlace: true);
        var terminal = new Terminal(screen, canAsk: false);

        terminal.Progress(0.5, "half", of: "first");
        await Until(() => screen.Text.Contains("first", StringComparison.Ordinal));
        terminal.Plain("a line");
        terminal.Line("another line");

        var after = screen.Text[screen.Text.LastIndexOf("another line", StringComparison.Ordinal)..];
        Assert.Contains("first", after, StringComparison.Ordinal);
        terminal.EndLine();
    }

    [Fact]
    public void A_progress_cut_to_the_consoles_width_never_wraps()
    {
        var screen = new Screen(inPlace: true, width: 80);
        var terminal = new Terminal(screen, canAsk: false);

        terminal.Progress(1, new string('x', 100), done: true, of: "one");

        Assert.All(Rows(screen.Text), row => Assert.True(row.TrimEnd().Length <= 80, row));
    }

    [Fact]
    public async Task A_progress_dropped_leaves_nothing_of_it()
    {
        var screen = new Screen(inPlace: true);
        var terminal = new Terminal(screen, canAsk: false);

        terminal.Progress(0.5, "half", of: "first");
        await Until(() => screen.Text.Contains("first", StringComparison.Ordinal));
        terminal.Drop("first");
        var dropped = screen.Text.Length;
        terminal.Line("a line");

        Assert.DoesNotContain("first", screen.Text[dropped..], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_question_gives_the_option_picked_with_the_arrow_keys()
    {
        var screen = new Screen(inPlace: true);
        var terminal = new Terminal(screen, canAsk: true);

        var answer = terminal.ChooseAsync("Which one?", Options, CancellationToken.None);
        screen.Keys.Press(ConsoleKey.DownArrow);
        screen.Keys.Press(ConsoleKey.Enter);

        Assert.Equal(1, await answer.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains(Options[1].Text, Rows(screen.Text).Last(row => row.Trim().Length > 0), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Enter_picks_the_first()
    {
        var screen = new Screen(inPlace: true);
        var terminal = new Terminal(screen, canAsk: true);

        var answer = terminal.ChooseAsync("Which one?", Options, CancellationToken.None);
        screen.Keys.Press(ConsoleKey.Enter);

        Assert.Equal(0, await answer.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_question_can_be_answered_elsewhere()
    {
        var screen = new Screen(inPlace: true);
        var terminal = new Terminal(screen, canAsk: true);
        using var elsewhere = new CancellationTokenSource();

        var answer = terminal.ChooseAsync("Which one?", Options, elsewhere.Token);
        await elsewhere.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer);
        terminal.Line("started on the page");
        Assert.Contains("started on the page", screen.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_progress_waits_while_a_question_is_asked_and_is_drawn_again_once_it_is_answered()
    {
        var screen = new Screen(inPlace: true);
        var terminal = new Terminal(screen, canAsk: true);

        var answer = terminal.ChooseAsync("Fetch the next one?", Options, CancellationToken.None);
        terminal.Progress(0.5, "half", of: "my-model@1");
        await Task.Delay(300);
        var whileAsked = screen.Text;
        screen.Keys.Press(ConsoleKey.Enter);
        await answer.WaitAsync(TimeSpan.FromSeconds(10));
        terminal.Progress(0.6, "more", of: "my-model@1");

        Assert.DoesNotContain("my-model@1", whileAsked, StringComparison.Ordinal);
        await Until(() => screen.Text.Contains("my-model@1", StringComparison.Ordinal));
        terminal.EndLine();
    }

    [Fact]
    public void A_progress_that_comes_after_the_console_is_closed_is_written_as_a_line()
    {
        var screen = new Screen(inPlace: true);
        var terminal = new Terminal(screen, canAsk: false);

        terminal.Close();
        terminal.Progress(0.5, "half", of: "first");

        var line = Assert.Single(screen.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("first", line, StringComparison.Ordinal);
    }

    [Fact]
    public void A_line_is_written_in_its_tones_colour_errors_red_warnings_yellow_good_news_green()
    {
        Assert.Equal(CodeOf(Color.Red), ColourOfWords(Tone.Error));
        Assert.Equal(CodeOf(Color.Yellow), ColourOfWords(Tone.Warning));
        Assert.Equal(CodeOf(Color.Green), ColourOfWords(Tone.Good));
        Assert.Null(ColourOfWords(Tone.Plain));
    }

    [Fact]
    public void A_web_address_in_a_line_is_a_link_to_it_without_the_sentence_around_it()
    {
        var screen = new Screen(inPlace: true, colours: true);
        var terminal = new Terminal(screen, canAsk: false);

        terminal.Line("The page: http://localhost:8790/, or none.\nThe job: https://taiverns.example/#/pools/a-pool/jobs/a-job", Tone.Good);

        Assert.Equal(["http://localhost:8790/", "https://taiverns.example/#/pools/a-pool/jobs/a-job"], LinkTargets(screen.Text));
        Assert.Contains(Rows(screen.Text), row => row.EndsWith("The page: http://localhost:8790/, or none.", StringComparison.Ordinal));
    }

    [Fact]
    public void A_link_has_no_underline_of_its_own_which_would_hide_the_terminals_mark_under_the_mouse()
    {
        var screen = new Screen(inPlace: true, colours: true);
        var terminal = new Terminal(screen, canAsk: false);

        terminal.Line("The page: http://localhost:8790/");

        Assert.Single(LinkTargets(screen.Text));
        Assert.DoesNotContain(Regex.Matches(screen.Text, @"\u001b\[([0-9;]*)m"), code => code.Groups[1].Value.Split(';').Contains("4"));
    }

    [Fact]
    public void Where_the_console_shows_no_colours_a_line_comes_without_them_or_links()
    {
        var screen = new Screen(inPlace: false);
        var terminal = new Terminal(screen, canAsk: false);

        terminal.Line("The job failed: https://taiverns.example/#/pools/a-pool", Tone.Error);

        Assert.DoesNotContain('\u001b', screen.Text);
        Assert.EndsWith("The job failed: https://taiverns.example/#/pools/a-pool" + Environment.NewLine, screen.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_line_another_process_wrote_keeps_its_own_colours_and_links_and_gets_none_more()
    {
        var screen = new Screen(inPlace: false);
        var terminal = new Terminal(screen, canAsk: false);
        var line = "\u001b[31mfailed\u001b[0m, see http://localhost:8790/";

        terminal.Plain(line);

        Assert.Equal(line + Environment.NewLine, screen.Text);
    }

    [Fact]
    public void The_peon_it_watches_writes_in_colour_where_this_console_shows_colours_and_nowhere_else()
    {
        var colours = new Terminal(new Screen(inPlace: true, colours: true), canAsk: false);
        var noColours = new Terminal(new Screen(inPlace: true), canAsk: false);
        var noTerminal = new Terminal(new Screen(inPlace: false), canAsk: false);

        Assert.Contains(Terminal.StyledVariable, colours.ChildEnvironment.Keys);
        Assert.Empty(noColours.ChildEnvironment);
        Assert.Empty(noTerminal.ChildEnvironment);
    }

    [Fact]
    public void Nobody_is_asked_where_the_output_isnt_a_terminal()
    {
        var terminal = new Terminal(new Screen(inPlace: false), canAsk: true);

        Assert.False(terminal.CanAsk);
    }

    [Fact]
    public void The_pace_is_the_bytes_a_second_over_the_last_moments()
    {
        var pace = new Pace(TimeSpan.FromSeconds(5));
        var at = DateTimeOffset.UnixEpoch;

        Assert.Null(pace.Add(at, 0));
        Assert.Equal(1000, pace.Add(at.AddSeconds(2), 2000));
        Assert.Null(pace.Add(at.AddSeconds(3), 10));
    }
}
