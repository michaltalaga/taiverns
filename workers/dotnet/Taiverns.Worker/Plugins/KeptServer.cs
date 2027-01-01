namespace Taiverns.Worker.Plugins;

/// <summary>A server running beside the peon, as its plugin uses it; tests give one of their own.</summary>
internal interface IRunningServer : IDisposable
{
    /// <summary>Whether it still runs: one that ended is started again for the next job.</summary>
    bool Running { get; }
}

/// <summary>
/// The one server a plugin keeps up between jobs while its model is loaded. It starts with the model's first job, and again
/// after a crash, or after a job that was cancelled: the servers can't be told to stop what they make, so cancelling ends them.
/// </summary>
/// <param name="program">The server's program, for the failures.</param>
/// <param name="made">What it makes ("mesh"), for the failures.</param>
internal sealed class KeptServer<TServer>(string program, string made) where TServer : class, IRunningServer
{
    private TServer? server;

    /// <summary>
    /// Does a job's work with the server, started with <paramref name="start"/> where none runs. A failure of the server's is
    /// thrown as the job's (<see cref="EngineServerException.Failure"/>), at its attempt <paramref name="attempt"/>.
    /// </summary>
    public async Task<T> UseAsync<T>(Func<Task<TServer>> start, Func<TServer, Task<T>> work, int attempt, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        try
        {
            var running = await RunningAsync(start);
            using (cancellation.Register(End)) return await work(running);
        }
        catch (Exception error) when (cancellation.IsCancellationRequested)
        {
            End();
            throw new OperationCanceledException($"The job was stopped, and {program} with it: it can't be told to stop a {made}.", error, cancellation);
        }
        catch (EngineServerException error)
        {
            if (server is not { Running: true }) End();
            throw error.Failure(attempt, made);
        }
    }

    /// <summary>Ends the server, if one runs.</summary>
    public void End() => Interlocked.Exchange(ref server, null)?.Dispose();

    private async Task<TServer> RunningAsync(Func<Task<TServer>> start)
    {
        if (server is { Running: true } running) return running;
        End();
        return server = await start();
    }
}
