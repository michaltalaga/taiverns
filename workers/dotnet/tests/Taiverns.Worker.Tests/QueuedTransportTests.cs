using Keryx.Core;
using Taiverns.Client.Transfer;

namespace Taiverns.Worker.Tests;

/// <summary>
/// The transport between Keryx's DTLS and its SCTP. DTLS's send hands on, on the sender's thread, the datagrams that came in
/// meanwhile; SCTP, taking one in the middle of its own send, changes the queue it is walking, and the send throws. The lower
/// transport here does the same: it hands each datagram it sends straight back, in the middle of the send.
/// </summary>
public sealed class QueuedTransportTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task What_the_lower_transport_hands_on_in_the_middle_of_a_send_is_received_outside_the_send_in_order()
    {
        var lower = new LoopbackTransport();
        var sent = Enumerable.Range(0, 1000).Select(i => BitConverter.GetBytes(i)).ToArray();
        var received = new List<(byte[] Datagram, bool InSend)>();
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new QueuedTransport(lower, error => all.TrySetException(error));
        transport.OnReceived += datagram =>
        {
            received.Add((datagram.ToArray(), lower.Sending));
            if (received.Count == sent.Length) all.TrySetResult();
        };

        foreach (var datagram in sent) transport.Send(datagram);
        await all.Task.WaitAsync(Patience);
        await transport.DisposeAsync();

        Assert.Equal(sent, received.Select(each => each.Datagram));
        Assert.DoesNotContain(received, each => each.InSend);
    }

    [Fact]
    public async Task A_handler_that_throws_is_reported_and_gets_nothing_more()
    {
        var lower = new LoopbackTransport();
        var thrown = new InvalidOperationException();
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handed = 0;
        var transport = new QueuedTransport(lower, error => failed.TrySetResult(error));
        transport.OnReceived += _ =>
        {
            handed++;
            throw thrown;
        };

        transport.Send([1]);
        transport.Send([2]);
        Assert.Same(thrown, await failed.Task.WaitAsync(Patience));
        await transport.DisposeAsync();

        Assert.Equal(1, handed);
    }

    /// <summary>Hands each datagram sent straight back, before the send returns, as Keryx's DTLS hands on what came meanwhile.</summary>
    private sealed class LoopbackTransport : IDatagramTransport
    {
        private readonly ThreadLocal<bool> sending = new();

        public int MaxDatagramSize => 1200;

        public event DatagramReceivedHandler? OnReceived;

        /// <summary>Whether the calling thread is in the middle of a send.</summary>
        public bool Sending => sending.Value;

        public void Send(ReadOnlySpan<byte> datagram)
        {
            sending.Value = true;
            try
            {
                OnReceived?.Invoke(datagram);
            }
            finally
            {
                sending.Value = false;
            }
        }
    }
}
