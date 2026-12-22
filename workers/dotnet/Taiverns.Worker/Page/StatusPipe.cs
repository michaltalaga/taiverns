using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Taiverns.Client;

namespace Taiverns.Worker.Page;

/// <summary>
/// How a watched peon and its watchdog talk, for the page the watchdog keeps (DESIGN.md, "The peon's page"): a named pipe of
/// the current user's, which the watchdog opens before it starts the peon and names to it with <see cref="Option"/>. The peon
/// tells what it is doing, and passes on what the page open on the dashboard asks (CONTEXT.md, decision 84), each line one
/// JSON <see cref="StatusLine"/>; the watchdog answers what was asked, each line one <see cref="PageReply"/>. The peon's
/// console stays its own, since native engines write to it too.
/// </summary>
public static class StatusPipe
{
    /// <summary>The option that names the pipe to the peon.</summary>
    public const string Option = "--status-pipe";

    /// <summary>Only the user who started the watchdog can open the pipe.</summary>
    internal const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    internal static readonly UTF8Encoding Encoding = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>The peon's end: connects to the watchdog's pipe, and gives a sink that writes to it.</summary>
    public static async Task<StatusPipeWriter> ConnectAsync(string name, CancellationToken cancellation)
    {
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, Options);
        try
        {
            await client.ConnectAsync(10_000, cancellation);
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
        return new StatusPipeWriter(client);
    }

    /// <summary>Reads what the peon says until the stream ends, and hands it to the sink, or, what the page asks, to <paramref name="asked"/>.</summary>
    public static Task ReadAsync(Stream stream, IStatusSink sink, CancellationToken cancellation, Action<PageAsk>? asked = null) => ReadLinesAsync<StatusLine>(stream, line =>
    {
        if (line.Log is { } log) sink.Log(log);
        if (line.Status is { } status) sink.Status(status);
        if (line.Ended is { } ended) sink.JobEnded(ended);
        if (line.Todos is { } todos) sink.Todos(todos);
        if (line.EndedTodo is { } todo) sink.TodoEnded(todo);
        if (line.Picture is { } picture) sink.Picture(picture);
        if (line.Ask is { } ask) asked?.Invoke(ask);
    }, cancellation);

    /// <summary>Reads lines of JSON until the stream ends. A line that isn't one is skipped.</summary>
    internal static async Task ReadLinesAsync<T>(Stream stream, Action<T> heard, CancellationToken cancellation) where T : class
    {
        using var reader = new StreamReader(stream, Encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        while (await reader.ReadLineAsync(cancellation) is { } text)
        {
            T? line;
            try { line = JsonSerializer.Deserialize<T>(text, Wire.Json); }
            catch (JsonException) { continue; }
            if (line is not null) heard(line);
        }
    }
}

/// <summary>One line of a status pipe: one of a log line, a status, a job that ended, a job's todos, a todo that ended, a todo's picture, or what the page asks.</summary>
public sealed record StatusLine([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LogLine? Log = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkerStatus? Status = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EndedJob? Ended = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JobTodos? Todos = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EndedTodo? EndedTodo = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TodoPicture? Picture = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PageAsk? Ask = null);

/// <summary>What the page asks, numbered by the peon, for the answer to name.</summary>
public sealed record PageAsk(long Id, PageRequest Request);

/// <summary>The watchdog's answer to a <see cref="PageAsk"/>.</summary>
public sealed record PageReply(long Id, PageAnswer Answer);

/// <summary>
/// The watchdog's end of a status pipe, for one run of the peon: it waits for the peon to connect, then hands what it says
/// to a sink, and answers what the page asks through it, until the peon is gone.
/// </summary>
public sealed class StatusPipeListener : IDisposable
{
    private readonly NamedPipeServerStream server;
    private readonly SemaphoreSlim replying = new(1, 1);

    public StatusPipeListener()
    {
        Name = $"taiverns-{Guid.NewGuid():N}";
        server = new NamedPipeServerStream(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, StatusPipe.Options);
    }

    public string Name { get; }

    /// <summary>Each request is answered beside the others, so that one that takes long holds up neither them nor what the peon says.</summary>
    public async Task ReadAsync(IStatusSink sink, CancellationToken cancellation, IPageAnswers? page = null)
    {
        await server.WaitForConnectionAsync(cancellation);
        await StatusPipe.ReadAsync(server, sink, cancellation, page is null ? null : ask => _ = Task.Run(() => ReplyAsync(page, ask, cancellation), CancellationToken.None));
    }

    private async Task ReplyAsync(IPageAnswers page, PageAsk ask, CancellationToken cancellation)
    {
        try
        {
            var reply = JsonSerializer.Serialize(new PageReply(ask.Id, await page.AnswerAsync(ask.Request, cancellation)), Wire.Json);
            await replying.WaitAsync(cancellation);
            try
            {
                await server.WriteAsync(StatusPipe.Encoding.GetBytes(reply + "\n"), cancellation);
                await server.FlushAsync(cancellation);
            }
            finally { replying.Release(); }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The peon is gone, and what it asked with it.
        }
    }

    public void Dispose() => server.Dispose();
}

/// <summary>
/// The peon's end of a status pipe: a sink that writes each call as a line, in order, from a queue of its own, so that the
/// worker never waits on the watchdog. If the queue fills, the oldest lines go; once the watchdog is gone, all of them do.
/// What the page asks goes the same way, and its answer comes back.
/// </summary>
public sealed class StatusPipeWriter : IStatusSink, IPageAnswers, IAsyncDisposable
{
    private readonly Channel<StatusLine> lines = Channel.CreateBounded<StatusLine>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly ConcurrentDictionary<long, TaskCompletionSource<PageAnswer>> asked = new();
    private readonly CancellationTokenSource closing = new();
    private readonly Stream stream;
    private readonly Task writing;
    private readonly Task hearing;
    private long asks;

    public StatusPipeWriter(Stream stream)
    {
        this.stream = stream;
        writing = Task.Run(WriteAsync);
        hearing = Task.Run(HearAsync);
    }

    public void Log(LogLine line) => lines.Writer.TryWrite(new StatusLine(Log: line));

    public void Status(WorkerStatus status) => lines.Writer.TryWrite(new StatusLine(Status: status));

    public void JobEnded(EndedJob job) => lines.Writer.TryWrite(new StatusLine(Ended: job));

    public void Todos(JobTodos todos) => lines.Writer.TryWrite(new StatusLine(Todos: todos));

    public void TodoEnded(EndedTodo todo) => lines.Writer.TryWrite(new StatusLine(EndedTodo: todo));

    public void Picture(TodoPicture picture) => lines.Writer.TryWrite(new StatusLine(Picture: picture));

    /// <summary>The watchdog's answer to what the page asks; none comes once the watchdog is gone, and <paramref name="cancellation"/> ends the wait.</summary>
    public async Task<PageAnswer> AnswerAsync(PageRequest request, CancellationToken cancellation)
    {
        var id = Interlocked.Increment(ref asks);
        var answer = asked[id] = new TaskCompletionSource<PageAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            lines.Writer.TryWrite(new StatusLine(Ask: new PageAsk(id, request)));
            return await answer.Task.WaitAsync(cancellation);
        }
        finally { asked.TryRemove(id, out _); }
    }

    /// <summary>Writes what is queued, then closes the pipe.</summary>
    public async ValueTask DisposeAsync()
    {
        lines.Writer.TryComplete();
        await writing;
        await closing.CancelAsync();
        await hearing;
        await stream.DisposeAsync();
    }

    private async Task HearAsync()
    {
        try
        {
            await StatusPipe.ReadLinesAsync<PageReply>(stream, reply =>
            {
                if (asked.TryGetValue(reply.Id, out var answer)) answer.TrySetResult(reply.Answer);
            }, closing.Token);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    private async Task WriteAsync()
    {
        try
        {
            await using var writer = new StreamWriter(stream, StatusPipe.Encoding, leaveOpen: true);
            await foreach (var line in lines.Reader.ReadAllAsync())
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(line, Wire.Json));
                if (lines.Reader.Count == 0) await writer.FlushAsync();
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            // The watchdog is gone: nobody is listening any more.
        }
        lines.Writer.TryComplete();
    }
}
