// The direct transfer between a worker and a client (DESIGN.md, "Files"): one data channel over WebRTC's layers, data only,
// with no SDP. The two sides swap these descriptions through the server, then connect; the npm client speaks the same wire.

namespace Taiverns.Client.Transfer;

/// <summary>
/// One side's half of a direct connection, sent to the other through the server: its ICE credentials, the SHA-256 fingerprint
/// of its certificate as SDP writes it ("sha-256 AB:CD:…"), and every candidate it gathered, as "candidate:…" lines.
/// </summary>
internal sealed record DirectDescription(string Ufrag, string Pwd, string Fingerprint, IReadOnlyList<string> Candidates);

/// <summary>
/// The STUN servers a side gathers with, as "host:port" (none gathers the machine's own addresses only), and the time the
/// whole connect gets: ICE, DTLS, SCTP and the channel's open.
/// </summary>
internal sealed record DirectOptions(IReadOnlyList<string> StunServers, TimeSpan Timeout)
{
    public static DirectOptions Default { get; } = new(["stun.cloudflare.com:3478"], TimeSpan.FromSeconds(15));
}

/// <summary>A file a client serves to the worker: its size, and how to read it.</summary>
internal sealed record DirectSource(long Size, Func<Stream> Open);

/// <summary>No direct path: the connect failed or timed out, or the connection broke off. The files go through the store instead.</summary>
internal sealed class DirectPathException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The other side answered a request with an error: it has no such file, or the bytes didn't have their sha256.</summary>
internal sealed class DirectRefusedException(string message) : Exception(message);
