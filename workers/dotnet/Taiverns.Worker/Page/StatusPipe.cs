using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Taiverns.Client;

namespace Taiverns.Worker.Page;

/// <summary>
/// How a watched peon tells its watchdog what it is doing, for the page the watchdog serves (DESIGN.md, "The peon's page"):
/// a named pipe of the current user's, which the watchdog opens before it starts the peon and names to it with
/// <see cref="Option"/>. Each line is one JSON <see cref="StatusLine"/>. The peon's console stays its own, since native
/// engines write to it too.
/// </summary>
public static class StatusPipe
{
    /// <summary>The option that names the pipe to the peon.</summary>
    public const string Option = "--status-pipe";

    /// <summary>Only the user who started the watchdog can open the pipe.</summary>
    internal const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    /// <summary>The peon's end: connects to the watchdog's pipe, and gives a sink that writes to it.</summary>
    public static async Task<StatusPipeWriter> ConnectAsync(string name, CancellationToken cancellation)
    {
        var client = new NamedPipeClientStream(".", name, PipeDirection.Out, Options);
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

    /// <summary>Reads lines until the stream ends, and hands each to the sink. A line that isn't one is skipped.</summary>
    public static async Task ReadAsync(Stream stream, IStatusSink sink, CancellationToken cancellation)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        while (await reader.ReadLineAsync(cancellation) is { } text)
        {
            StatusLine? line;
            try { line = JsonSerializer.Deserialize<StatusLine>(text, Wire.Json); }
            catch (JsonException) { continue; }
            if (line?.Log is { } log) sink.Log(log);
            if (line?.Status is { } status) sink.Status(status);
            if (line?.Ended is { } ended) sink.JobEnded(ended);
            if (line?.Todos is { } todos) sink.Todos(todos);
            if (line?.EndedTodo is { } todo) sink.TodoEnded(todo);
            if (line?.Picture is { } picture) sink.Picture(picture);
        }
    }
}

/// <summary>One line of a status pipe: one of a log line, a status, a job that ended, a job's todos, a todo that ended, or a todo's picture.</summary>
public sealed record StatusLine([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LogLine? Log = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkerStatus? Status = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EndedJob? Ended = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JobTodos? Todos = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EndedTodo? EndedTodo = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TodoPicture? Picture = null);

/// <summary>
/// The watchdog's end of a status pipe, for one run of the peon: it waits for the peon to connect, then hands what it says
/// to a sink until the peon is gone.
/// </summary>
public sealed class StatusPipeListener : IDisposable
{
    private readonly NamedPipeServerStream server;

    public StatusPipeListener()
    {
        Name = $"taiverns-{Guid.NewGuid():N}";
        server = new NamedPipeServerStream(Name, PipeDirection.In, 1, PipeTransmissionMode.Byte, StatusPipe.Options);
    }

    public string Name { get; }

    public async Task ReadAsync(IStatusSink sink, CancellationToken cancellation)
    {
        await server.WaitForConnectionAsync(cancellation);
        await StatusPipe.ReadAsync(server, sink, cancellation);
    }

    public void Dispose() => server.Dispose();
}

/// <summary>
/// The peon's end of a status pipe: a sink that writes each call as a line, in order, from a queue of its own, so that the
/// worker never waits on the watchdog. If the queue fills, the oldest lines go; once the watchdog is gone, all of them do.
/// </summary>
public sealed class StatusPipeWriter : IStatusSink, IAsyncDisposable
{
    private readonly Channel<StatusLine> lines = Channel.CreateBounded<StatusLine>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Stream stream;
    private readonly Task writing;

    public StatusPipeWriter(Stream stream)
    {
        this.stream = stream;
        writing = Task.Run(WriteAsync);
    }

    public void Log(LogLine line) => lines.Writer.TryWrite(new StatusLine(Log: line));

    public void Status(WorkerStatus status) => lines.Writer.TryWrite(new StatusLine(Status: status));

    public void JobEnded(EndedJob job) => lines.Writer.TryWrite(new StatusLine(Ended: job));

    public void Todos(JobTodos todos) => lines.Writer.TryWrite(new StatusLine(Todos: todos));

    public void TodoEnded(EndedTodo todo) => lines.Writer.TryWrite(new StatusLine(EndedTodo: todo));

    public void Picture(TodoPicture picture) => lines.Writer.TryWrite(new StatusLine(Picture: picture));

    /// <summary>Writes what is queued, then closes the pipe.</summary>
    public async ValueTask DisposeAsync()
    {
        lines.Writer.TryComplete();
        await writing;
        await stream.DisposeAsync();
    }

    private async Task WriteAsync()
    {
        try
        {
            await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true);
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
