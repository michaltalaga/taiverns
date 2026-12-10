using System.Globalization;
using System.Net;
using System.Threading.Channels;
using Keryx.Dtls;
using Keryx.Ice;
using Keryx.Sctp;
using Keryx.Stun;

namespace Taiverns.Client.Transfer;

/// <summary>A message off the channel: UTF-8 JSON text, or bytes. The payload is a copy, the connection's own.</summary>
internal readonly record struct DirectMessage(bool Binary, byte[] Payload);

/// <summary>
/// The layers under one side of a direct connection, from Keryx: ICE over UDP, DTLS 1.2 on the pair ICE selects, SCTP over
/// DTLS through a <see cref="QueuedTransport"/>, and one data channel. The worker offers: it is ICE's controlling side, DTLS's
/// client and SCTP's initiator, and opens the channel, on stream 0. The client answers, and plays the other parts.
/// </summary>
internal sealed class DirectLink : IAsyncDisposable
{
    /// <summary>The channel's label; its protocol is empty.</summary>
    public const string Label = "taiverns";

    /// <summary>The one cipher suite of the wire. Keryx offers it first for an ECDSA certificate, and prefers it as a server.</summary>
    public const string CipherSuite = "TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256";

    private const string FingerprintAlgorithm = "sha-256";
    private const int SctpPort = 5000;

    /// <summary>How long gathering waits for the STUN servers; the machine's own addresses are there at once.</summary>
    private static readonly TimeSpan Gathering = TimeSpan.FromSeconds(3);

    /// <summary>How long a graceful SCTP shutdown may take before the layers go anyway.</summary>
    private static readonly TimeSpan ShutdownTime = TimeSpan.FromSeconds(1);

    private readonly bool worker;
    private readonly DirectOptions options;
    private readonly IceAgent ice;
    private readonly DtlsCertificate certificate;
    private readonly Channel<DirectMessage> inbox = Channel.CreateUnbounded<DirectMessage>(new UnboundedChannelOptions { SingleReader = true });
    // Null when the connection ended before the channel opened.
    private readonly TaskCompletionSource<DataChannel?> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DirectDescription? remote;
    private DtlsTransport? dtls;
    // What SCTP takes from DTLS, handed on by a loop of its own.
    private QueuedTransport? queued;
    private SctpAssociation? sctp;
    private DataChannel? channel;
    private int connecting;
    private bool connected;
    private int disposed;

    private DirectLink(bool worker, DirectOptions options)
    {
        this.worker = worker;
        this.options = options;
        // No mDNS: the wire's candidates carry addresses, and a name in one is a candidate that can't be parsed, so it's ignored.
        var agent = new IceAgentOptions { Role = worker ? IceRole.Controlling : IceRole.Controlled, ResolveMdnsCandidates = false };
        foreach (var server in options.StunServers) agent.StunServerHosts.Add(StunServer(server));
        ice = new IceAgent(agent);
        ice.OnStateChanged += (_, state) => { if (state is IceAgentState.Failed or IceAgentState.Closed) End(); };
        certificate = DtlsCertificate.GenerateSelfSigned(Label);
    }

    /// <summary>The messages that came on the channel, in order; complete once the connection has ended.</summary>
    public ChannelReader<DirectMessage> Inbox => inbox.Reader;

    public bool Ended => ended.Task.IsCompleted;

    /// <summary>The worker's side: gathered, and described for the client.</summary>
    public static Task<(DirectLink Link, DirectDescription Description)> OfferAsync(DirectOptions options, CancellationToken cancellation) => StartAsync(null, options, cancellation);

    /// <summary>The client's side, answering <paramref name="offer"/>: gathered, and described for the worker.</summary>
    public static Task<(DirectLink Link, DirectDescription Description)> AnswerAsync(DirectDescription offer, DirectOptions options, CancellationToken cancellation) => StartAsync(offer, options, cancellation);

    /// <summary>Starts the worker's side, or with an <paramref name="offer"/> the client's. What fails on the way is no direct path.</summary>
    private static async Task<(DirectLink Link, DirectDescription Description)> StartAsync(DirectDescription? offer, DirectOptions options, CancellationToken cancellation)
    {
        DirectLink? link = null;
        try
        {
            link = new DirectLink(worker: offer is null, options);
            // The client listens before it gathers, as the worker's DTLS client says hello as soon as its own checks succeed.
            if (offer is not null) link.Listen(offer);
            var description = await link.GatherAsync(cancellation);
            // And it checks the worker's candidates while its answer is on the way.
            if (offer is not null) link.Meet(offer);
            return (link, description);
        }
        catch (Exception error)
        {
            if (link is not null) await link.DisposeAsync();
            if (error is DirectPathException || error is OperationCanceledException && cancellation.IsCancellationRequested) throw;
            throw new DirectPathException("The direct connection couldn't start.", error);
        }
    }

    /// <summary>
    /// Connects to the other side within the options' timeout: the worker with the client's <paramref name="answer"/>, the client,
    /// which met the offer when it answered, with none. Once connected, the connection owns the link.
    /// </summary>
    public async Task<DirectConnection> ConnectAsync(DirectDescription? answer, CancellationToken cancellation)
    {
        if (Interlocked.Exchange(ref connecting, 1) == 1) throw new InvalidOperationException("A direct link connects once.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(options.Timeout);
        try
        {
            if (answer is not null)
            {
                Listen(answer);
                Meet(answer);
            }
            if (!await ice.WaitForConnectedAsync(options.Timeout, timeout.Token)) throw new DirectPathException("No pair of candidates reached the other side.");
            await dtls!.HandshakeAsync(timeout.Token);
            if (dtls.NegotiatedCipherSuite != CipherSuite || !dtls.UsedExtendedMasterSecret) throw new DirectPathException($"DTLS was negotiated with {dtls.NegotiatedCipherSuite}, the extended master secret {(dtls.UsedExtendedMasterSecret ? "on" : "off")}, not {CipherSuite} with it on.");
            await sctp!.ConnectAsync(timeout.Token);
            var open = await opened.Task.WaitAsync(timeout.Token) ?? throw new DirectPathException("The connection ended before its channel opened.");
            connected = true;
            return new DirectConnection(this, open, PathOf(ice.SelectedPair));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new DirectPathException($"No direct connection within {options.Timeout}.");
        }
        catch (Exception error) when (error is not (DirectPathException or OperationCanceledException))
        {
            throw new DirectPathException("The direct connection failed.", error);
        }
    }

    /// <summary>Tears the association down at once, which the other side hears, when the file protocol is out of step.</summary>
    public void Abort()
    {
        sctp?.Abort("The file protocol is out of step.");
        End();
    }

    /// <summary>Closes all the link opened, unless a connection has taken it over.</summary>
    public ValueTask ReleaseAsync() => connected ? ValueTask.CompletedTask : DisposeAsync();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;
        if (sctp is { State: SctpAssociationState.Established })
        {
            // Gracefully, so that the other side's serving ends as a close, not as an error.
            sctp.Shutdown();
            await Task.WhenAny(ended.Task, Task.Delay(ShutdownTime));
        }
        sctp?.Dispose();
        dtls?.Dispose();
        if (queued is not null) await queued.DisposeAsync();
        // It waits for its loops to stop.
        await Task.Run(ice.Dispose);
        certificate.Dispose();
        End();
    }

    private async Task<DirectDescription> GatherAsync(CancellationToken cancellation)
    {
        using (var gathering = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
        {
            // Whatever the STUN servers answered by then: a cancelled gathering keeps what it has.
            gathering.CancelAfter(Gathering);
            await ice.StartGatheringAsync(gathering.Token);
        }
        cancellation.ThrowIfCancellationRequested();
        return new DirectDescription(ice.LocalUfrag, ice.LocalPassword, $"{FingerprintAlgorithm} {certificate.Sha256Fingerprint}", [.. ice.LocalCandidates.Select(candidate => candidate.ToAttributeString())]);
    }

    /// <summary>Sets up DTLS and SCTP for <paramref name="other"/>'s certificate: the worker opens its channel, the client waits for it.</summary>
    private void Listen(DirectDescription other)
    {
        var fingerprint = FingerprintHex(other.Fingerprint) ?? throw new DirectPathException($"The other side's fingerprint isn't a SHA-256 one as SDP writes it: {other.Fingerprint}");
        if (string.IsNullOrEmpty(other.Ufrag) || string.IsNullOrEmpty(other.Pwd)) throw new DirectPathException("The other side's description has no ICE credentials.");
        remote = other;
        // Data only: no use_srtp, so no SRTP profiles.
        dtls = new DtlsTransport(ice.Transport, new DtlsConfig { Role = worker ? DtlsRole.Client : DtlsRole.Server, Certificate = certificate, ExpectedRemoteFingerprintSha256 = fingerprint, SrtpProfiles = [], HandshakeTimeout = options.Timeout });
        dtls.OnStateChanged += (_, state) => { if (state is DtlsTransportState.Closed or DtlsTransportState.Failed) End(); };
        // Not straight on DTLS: SCTP would take datagrams on the thread that sends, in the middle of its own send.
        queued = new QueuedTransport(dtls, error => Break(new DirectPathException("SCTP failed on a datagram that came.", error)));
        // No I-DATA, not even with a peer that offers it: the npm client's SCTP has none, and the wire is the same with both.
        sctp = new SctpAssociation(queued, new SctpAssociationConfig { LocalPort = SctpPort, RemotePort = SctpPort, IsInitiator = worker, UsesEvenStreamIds = worker, EnableInterleaving = false });
        sctp.OnClosed += End;
        if (worker)
        {
            // Reliable and ordered; as DTLS's client the worker takes the even streams, so this is stream 0.
            var mine = sctp.CreateChannel(Label);
            Attach(mine);
            mine.OnOpen += () => opened.TrySetResult(mine);
            if (mine.State == DataChannelState.Open) opened.TrySetResult(mine);
        }
        else
        {
            // The handler is the one place to hear the channel's first messages: they are dispatched right after it.
            sctp.OnChannelOpened += theirs =>
            {
                if (theirs.Label != Label || channel is not null) return;
                Attach(theirs);
                opened.TrySetResult(theirs);
            };
            sctp.Start();
        }
    }

    private void Attach(DataChannel attached)
    {
        channel = attached;
        attached.OnMessage += (binary, payload) => inbox.Writer.TryWrite(new DirectMessage(binary, payload.ToArray()));
        attached.OnClosed += End;
    }

    /// <summary>Hands ICE <paramref name="other"/>'s credentials and candidates. A candidate that can't be parsed, or isn't UDP, is ignored.</summary>
    private void Meet(DirectDescription other)
    {
        ice.SetRemoteCredentials(other.Ufrag, other.Pwd);
        foreach (var line in other.Candidates)
            if (IceCandidate.TryParse(line, out var candidate) && candidate.IsUdp) ice.AddRemoteCandidate(candidate);
    }

    /// <summary>
    /// Local when both ends of the pair are host candidates. A check that reaches a side before the other's description has
    /// made its sender a peer-reflexive candidate there, though it is one of the host candidates the description lists, so
    /// those count as host candidates too.
    /// </summary>
    /// <summary>
    /// "local" when both ends of the pair are host candidates. A peer-reflexive remote counts as one when its address is one
    /// of the other side's host addresses, whatever its port: some stacks (werift) send their checks from sockets bound to
    /// every address, so a check leaves from the address the route picks with the port of another candidate.
    /// </summary>
    private string PathOf(IceCandidatePair? pair)
    {
        if (pair is null) return DirectConnection.InternetPath;
        var hosts = remote!.Candidates.Select(line => IceCandidate.TryParse(line, out var candidate) && candidate.Type == IceCandidateType.Host ? Plain(candidate.EndPoint.Address) : null).OfType<IPAddress>();
        var remoteHost = pair.Remote.Type == IceCandidateType.Host || hosts.Contains(Plain(pair.Remote.EndPoint.Address));
        return pair.Local.Type == IceCandidateType.Host && remoteHost ? DirectConnection.LocalPath : DirectConnection.InternetPath;
    }

    private static IPAddress Plain(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private void End()
    {
        inbox.Writer.TryComplete();
        opened.TrySetResult(null);
        ended.TrySetResult();
    }

    /// <summary>Ends the link because <paramref name="error"/> broke it: what reads the inbox hears why.</summary>
    private void Break(Exception error)
    {
        inbox.Writer.TryComplete(error);
        End();
    }

    /// <summary>The hex of a "sha-256 AB:CD:…" fingerprint, as Keryx compares it, or null when it isn't one.</summary>
    private static string? FingerprintHex(string? fingerprint)
    {
        var parts = fingerprint?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (parts is not [var algorithm, var hex] || !algorithm.Equals(FingerprintAlgorithm, StringComparison.OrdinalIgnoreCase)) return null;
        var bytes = hex.Split(':');
        return bytes.Length == 32 && bytes.All(part => part.Length == 2 && part.All(char.IsAsciiHexDigit)) ? hex.ToUpperInvariant() : null;
    }

    /// <summary>A STUN server from "host:port", "[v6]:port" or a bare host, which gets STUN's port.</summary>
    private static StunServerOptions StunServer(string server)
    {
        var colon = server.LastIndexOf(':');
        var hasPort = server.StartsWith('[') ? colon > server.IndexOf(']') : colon > 0 && colon == server.IndexOf(':');
        if (!hasPort) return new StunServerOptions(server.Trim('[', ']'));
        return int.TryParse(server.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? new StunServerOptions(server[..colon].Trim('[', ']'), port) : throw new ArgumentException($"The STUN server {server} isn't \"host:port\".", nameof(server));
    }
}
