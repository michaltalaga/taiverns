using Taiverns.Worker.Plugins.TrellisCpp;

namespace Taiverns.Worker.Tests;

/// <summary>A server of the trellis.cpp family that makes what the test says, keeping every ask it was given.</summary>
internal sealed class FakeMeshServer(ServerStart start, Func<IMeshAsk, Action<string>, CancellationToken, Task<byte[]>> make) : IMeshServer
{
    public ServerStart Start { get; } = start;
    public List<IMeshAsk> Asks { get; } = [];
    public bool Running { get; set; } = true;
    public bool Disposed { get; private set; }

    public Task<byte[]> MakeAsync(IMeshAsk ask, Action<string> line, CancellationToken cancellation)
    {
        Asks.Add(ask);
        return make(ask, line, cancellation);
    }

    public void Dispose()
    {
        Disposed = true;
        Running = false;
    }
}
