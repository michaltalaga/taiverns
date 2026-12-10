using System.Threading.Channels;
using Keryx.Core;

namespace Taiverns.Client.Transfer;

/// <summary>
/// A transport over another that hands on what it receives from a loop of its own, in order and one at a time, never on the
/// thread the other raised it on. It stands between Keryx's DTLS and its SCTP. DTLS's send also hands on the datagrams that
/// came in meanwhile, on the sender's thread; SCTP sends in the middle of walking its queue of chunks, under a lock the same
/// thread may take again, so a SACK taken there changes the queue under the walk, and SCTP's send throws ("Collection was
/// modified"). Through this transport, SCTP takes no datagram while it is sending.
/// </summary>
internal sealed class QueuedTransport : IDatagramTransport, IAsyncDisposable
{
    private readonly IDatagramTransport lower;
    private readonly Action<Exception> failed;
    // Unbounded: SCTP's peer may have no more in flight than the window SCTP advertises, and each datagram here passed DTLS.
    // Written on every thread DTLS hands on from; its reader never continues on a writer's thread (AllowSynchronousContinuations
    // is off), which is the point.
    private readonly Channel<byte[]> received = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task handing;

    /// <summary>Starts handing on what <paramref name="lower"/> receives. A handler that throws stops it, and <paramref name="failed"/> hears why.</summary>
    public QueuedTransport(IDatagramTransport lower, Action<Exception> failed)
    {
        this.lower = lower;
        this.failed = failed;
        lower.OnReceived += Queue;
        handing = Task.Run(HandOnAsync);
    }

    public int MaxDatagramSize => lower.MaxDatagramSize;

    public event DatagramReceivedHandler? OnReceived;

    public void Send(ReadOnlySpan<byte> datagram) => lower.Send(datagram);

    /// <summary>Stops listening, and waits for the loop to hand on what it already took.</summary>
    public async ValueTask DisposeAsync()
    {
        lower.OnReceived -= Queue;
        received.Writer.TryComplete();
        await handing;
    }

    private void Queue(ReadOnlySpan<byte> datagram) => received.Writer.TryWrite(datagram.ToArray());

    private async Task HandOnAsync()
    {
        await foreach (var datagram in received.Reader.ReadAllAsync())
        {
            try
            {
                OnReceived?.Invoke(datagram);
            }
            catch (Exception error)
            {
                // What took the datagram is in a state no one knows: nothing more goes to it.
                received.Writer.TryComplete();
                failed(error);
                return;
            }
        }
    }
}
