// The layers of a direct connection, built from werift's packages, with no media and no SDP: ICE (RFC 8445) finds a
// path, DTLS 1.2 (RFC 6347) secures it with the certificates the descriptions vouch for, SCTP (RFC 8261) carries
// messages over it, and one data channel, opened with DCEP (RFC 8832), holds the file protocol.
//
//                  worker              client
//   ICE            controlling         controlled
//   DTLS           client              server, which asks for the worker's certificate
//   SCTP           sends INIT          answers it
//   data channel   opens it            accepts it

import { createHash, X509Certificate } from "node:crypto";
import type { AddressInfo } from "node:net";
import { CipherContext, DtlsClient, DtlsServer, type DtlsSocket, type DtlsSocketOptions, DtlsVersion, HashAlgorithm, NamedCurveAlgorithm, type SignatureHash, SignatureAlgorithm } from "werift-dtls";
import { Connection } from "werift-ice";
import { SCTP, WEBRTC_PPID } from "werift-sctp";
import type { Channel, DirectPath, Message } from "./connection";
import { fingerprintOf, type Remote } from "./description";
import { DirectPathError } from "./errors";

/** The SCTP port of both sides, as WebRTC uses it. */
const sctpPort = 5000;
/** The one stream, the even one a DTLS client opens (RFC 8832, section 6). */
const channelStream = 0;
/** The data channel's label, which the worker opens it with. */
export const channelLabel = "taiverns";
const dataChannelOpen = 0x03;
const dataChannelAck = 0x02;
/** DATA_CHANNEL_OPEN's channel type: reliable and ordered. */
const reliableOrdered = 0x00;

/** How long gathering may take: after that, the description holds what was found, whatever STUN answered. */
export const gatheringMs = 3_000;

/** A side's certificate: self-signed, ECDSA P-256 with SHA-256, made anew for each connection. */
export interface Certificate {
    certPem: string;
    keyPem: string;
    signatureHash: SignatureHash;
    fingerprint: string;
}

export async function newCertificate(): Promise<Certificate> {
    const { certPem, keyPem, signatureHash } = await CipherContext.createSelfSignedCertificateWithKey({ signature: SignatureAlgorithm.ecdsa_3, hash: HashAlgorithm.sha256_4 }, NamedCurveAlgorithm.secp256r1_23);
    return { certPem, keyPem, signatureHash, fingerprint: fingerprintOf(new X509Certificate(certPem).raw) };
}

/** A STUN server's `host:port` (an IPv6 host in brackets) as werift takes it. */
function stunAddress(server: string): [string, number] {
    const match = /^\[?([^\]]+?)\]?:(\d{1,5})$/.exec(server.trim());
    const port = Number(match?.[2]);
    if (match === null || port < 1 || port > 65535) throw new Error(`"${server}" is not a STUN server's host:port.`);
    return [match[1]!, port];
}

/**
 * An ICE agent that has gathered its candidates: host ones, and one through the first STUN server, which is the only one
 * werift asks. Gathering stops after `gatheringMs`, whatever STUN answered by then.
 */
export async function gather(controlling: boolean, stunServers: readonly string[]): Promise<Connection> {
    const [stun] = stunServers;
    const ice = new Connection(controlling, { useIpv4: true, useIpv6: true });
    // werift asks Google's STUN server when it is given none: no server means host candidates only.
    ice.stunServer = stun === undefined ? undefined : stunAddress(stun);
    let timer: NodeJS.Timeout | undefined;
    await Promise.race([ice.gatherCandidates(), new Promise((resolve) => (timer = setTimeout(resolve, gatheringMs)))]);
    clearTimeout(timer);
    return ice;
}

const iceClosing = new WeakMap<Connection, Promise<void>>();

/** Closes the agent and its sockets, once, however many parts of a connection let go of it. */
export function closeIce(ice: Connection): Promise<void> {
    let closing = iceClosing.get(ice);
    if (closing === undefined) {
        closing = ice.close().catch(() => {});
        iceClosing.set(ice, closing);
    }
    return closing;
}

/** Hands the remote side's ICE credentials and candidates to the agent, all of them: there is no trickle. */
async function meet(ice: Connection, remote: Remote): Promise<void> {
    // On the worker, werift would nominate every pair it checks (aggressive nomination) unless it believes the other side is
    // ICE lite; then it nominates the first pair that works with a second check (regular nomination), as the spec has it.
    // Nothing of that belief goes on the wire, and it is dropped once ICE is connected.
    ice.setRemoteParams({ iceLite: ice.iceControlling, usernameFragment: remote.ufrag, password: remote.pwd });
    for (const candidate of remote.candidates) await ice.addRemoteCandidate(candidate);
    await ice.addRemoteCandidate(undefined);
}

/** RFC 7983: a datagram whose first byte is in 20..63 is DTLS. */
const isDtls = (data: Buffer) => data.length > 0 && data[0]! >= 20 && data[0]! <= 63;

/**
 * DTLS's view of ICE: the DTLS datagrams the agent receives, and sends over the nominated pair, which wait until ICE is
 * connected (the client's DTLS server is listening before that, and werift would drop what it sends too early).
 */
class IceDatagrams {
    readonly type = "ice";
    /** ICE already checked the path: DTLS takes no address as the peer's identity. */
    readonly peerAuthenticated = true;
    closed = false;
    onData: (data: Buffer, address: readonly [string, number]) => void = () => {};
    private readonly subscription: { unSubscribe: () => void };

    constructor(private readonly ice: Connection, private readonly connected: Promise<void>) {
        this.subscription = ice.onData.subscribe((data) => {
            if (!this.closed && isDtls(data)) this.onData(data, this.remote);
        });
    }

    get address(): AddressInfo {
        const [address, port] = this.remote;
        return { address, port, family: address.includes(":") ? "IPv6" : "IPv4" };
    }

    get rinfo(): { address: string; port: number } {
        const [address, port] = this.remote;
        return { address, port };
    }

    /** DTLS may note where a datagram came from; ICE sends over the nominated pair whatever it notes. */
    set rinfo(_address: unknown) {}

    private get remote(): readonly [string, number] {
        return this.ice.nominated?.remoteAddr ?? ["0.0.0.0", 0];
    }

    readonly send = async (data: Buffer): Promise<void> => {
        await this.connected;
        if (!this.closed) await this.ice.send(data);
    };

    /** Detaches DTLS from ICE; the link closes ICE itself. */
    readonly close = async (): Promise<void> => {
        this.closed = true;
        this.subscription.unSubscribe();
    };
}

/** DTLS 1.2 only, AES-128-GCM with ECDHE-ECDSA, the extended master secret, no SRTP, and the peer's certificate checked against its fingerprint. */
function dtlsOptions(transport: IceDatagrams, certificate: Certificate, remote: Remote): DtlsSocketOptions {
    return {
        transport: transport as unknown as DtlsSocketOptions["transport"],
        cert: certificate.certPem,
        key: certificate.keyPem,
        signatureHash: certificate.signatureHash,
        extendedMasterSecret: true,
        protocolVersions: [DtlsVersion.V1_2],
        srtpProfiles: [],
        peerIdentityMode: "authenticated-single-peer",
        addressValidation: "ice-authenticated",
        verifyRemoteCertificate: (der) => createHash("sha256").update(der).digest().equals(remote.fingerprint),
    };
}

/** Settles when the DTLS handshake does: connected, or failed with what failed it (a fingerprint that doesn't match, an alert). */
function handshakeOf(dtls: DtlsSocket): Promise<void> {
    return new Promise((resolve, reject) => {
        dtls.onConnect.once(() => resolve());
        dtls.onError.once((error) => reject(error));
        dtls.onClose.once(() => reject(new Error("DTLS closed during the handshake.")));
    });
}

/** An SCTP association over DTLS, sending INIT or answering it. */
function sctpOver(dtls: DtlsSocket, sendsInit: boolean): SCTP {
    const transport = { send: (data: Buffer) => dtls.send(data), close: () => {} };
    const sctp = sendsInit ? SCTP.client(transport, sctpPort) : SCTP.server(transport, sctpPort);
    // werift hands each packet to SCTP in a promise nobody awaits, so one it fails on would end the process as an
    // unhandled rejection: the packets go to SCTP here instead, and a failure drops the packet.
    const handle = (sctp as unknown as { handleData(data: Buffer): Promise<void> }).handleData.bind(sctp);
    dtls.onData.subscribe((data) => void handle(data).catch(() => {}));
    return sctp;
}

/** Settles when the association is established. */
function establishedOf(sctp: SCTP): Promise<void> {
    return sctp.state === "connected" ? Promise.resolve() : sctp.stateChanged.connected.asPromise().then(() => {});
}

/** DATA_CHANNEL_OPEN (RFC 8832, section 5.1), big-endian: reliable and ordered, priority 0, no protocol. */
function openMessage(label: string): Buffer {
    const name = Buffer.from(label, "utf8");
    const head = Buffer.alloc(12);
    head.writeUInt8(dataChannelOpen, 0);
    head.writeUInt8(reliableOrdered, 1);
    head.writeUInt16BE(0, 2);
    head.writeUInt32BE(0, 4);
    head.writeUInt16BE(name.length, 8);
    head.writeUInt16BE(0, 10);
    return Buffer.concat([head, name]);
}

/** The label a DATA_CHANNEL_OPEN names; null when the message is none. */
function labelOf(message: Buffer): string | null {
    if (message.length < 12 || message[0] !== dataChannelOpen) return null;
    const labelLength = message.readUInt16BE(8);
    const protocolLength = message.readUInt16BE(10);
    return message.length < 12 + labelLength + protocolLength ? null : message.toString("utf8", 12, 12 + labelLength);
}

/** `promise`, or a rejection with the signal's reason once it aborts. */
function unlessAborted<T>(promise: Promise<T>, signal: AbortSignal): Promise<T> {
    return new Promise((resolve, reject) => {
        const onAbort = () => reject(signal.reason);
        if (signal.aborted) return onAbort();
        signal.addEventListener("abort", onAbort, { once: true });
        promise.then(resolve, reject).finally(() => signal.removeEventListener("abort", onAbort));
    });
}

/**
 * The layers of one connection and its data channel: messages to send, messages received in order, and the end of it
 * all, when either side closes or a layer fails.
 */
export class Link implements Channel {
    private readonly messages: Message[] = [];
    private readonly readers: ((message: Message | null) => void)[] = [];
    private readonly ended = new AbortController();
    private closing: Promise<void> | null = null;
    private readonly acknowledged = Promise.withResolvers<void>();
    private readonly opened = Promise.withResolvers<string>();
    private nominated: DirectPath | null = null;

    constructor(private readonly ice: Connection, private readonly remote: Remote, private readonly dtls: DtlsSocket, private readonly sctp: SCTP) {
        sctp.onReceive.subscribe((stream, ppid, data) => this.receiveFrom(stream, ppid, data));
        sctp.stateChanged.closed.subscribe(() => void this.close(new DirectPathError("The other side closed the direct connection.")));
        dtls.onClose.subscribe(() => void this.close(new DirectPathError("The other side closed the direct connection.")));
        dtls.onError.subscribe((error) => void this.close(error));
        ice.stateChanged.subscribe((state) => {
            if (state === "failed" || state === "closed") void this.close(new DirectPathError("The direct path was lost."));
        });
    }

    /** The path of the nominated pair, as it was when the channel opened. */
    get path(): DirectPath {
        if (this.nominated === null) throw new Error("The channel isn't open yet.");
        return this.nominated;
    }

    /** Whether the link has ended, from either side. */
    get isClosed(): boolean {
        return this.ended.signal.aborted;
    }

    /** The next message, in order; null once the link has ended and every message received before was read. */
    receive(): Promise<Message | null> {
        const message = this.messages.shift();
        if (message !== undefined) return Promise.resolve(message);
        if (this.isClosed) return Promise.resolve(null);
        return new Promise((resolve) => this.readers.push(resolve));
    }

    /** Sends text, as PPID 51. Resolves once SCTP took it all, which is how the sender waits for the network. */
    sendText(text: string): Promise<void> {
        return this.send(WEBRTC_PPID.STRING, Buffer.from(text, "utf8"));
    }

    /** Sends bytes, as PPID 53; never none. */
    sendBinary(bytes: Uint8Array): Promise<void> {
        return this.send(WEBRTC_PPID.BINARY, Buffer.from(bytes.buffer, bytes.byteOffset, bytes.byteLength));
    }

    /** `promise`, or a DirectPathError once the link ends. */
    until<T>(promise: Promise<T>): Promise<T> {
        return unlessAborted(promise, this.ended.signal);
    }

    /** Ends the link: SCTP aborts the association, DTLS sends close_notify, ICE closes its sockets. Once, whoever calls it. */
    close(reason: unknown = new DirectPathError("The direct connection was closed.")): Promise<void> {
        if (this.closing !== null) return this.closing;
        // Taken before anything is stopped: stopping a layer fires its own close, which comes back here.
        const closed = Promise.withResolvers<void>();
        this.closing = closed.promise;
        this.ended.abort(reason instanceof DirectPathError ? reason : new DirectPathError("The direct connection broke off.", { cause: reason }));
        for (const reader of this.readers.splice(0)) reader(null);
        void (async () => {
            await this.sctp.stop().catch(() => {});
            await this.dtls.close({ notify: true }).catch(() => {});
            await closeIce(this.ice);
        })().then(closed.resolve);
        return this.closing;
    }

    /** The worker's side: opens the channel and waits for the client to acknowledge it. */
    async open(): Promise<void> {
        await this.send(WEBRTC_PPID.DCEP, openMessage(channelLabel));
        await this.until(this.acknowledged.promise);
        this.nominated = pathOf(this.ice, this.remote);
    }

    /** The client's side: waits for the worker to open the channel, and acknowledges it. */
    async accept(): Promise<void> {
        const label = await this.until(this.opened.promise);
        if (label !== channelLabel) throw new DirectPathError(`No direct path: the other side opened a channel for "${label}", not for "${channelLabel}".`);
        await this.send(WEBRTC_PPID.DCEP, Buffer.from([dataChannelAck]));
        this.nominated = pathOf(this.ice, this.remote);
    }

    private send(ppid: number, data: Buffer): Promise<void> {
        return this.until(this.sctp.send(channelStream, ppid, data, { ordered: true }));
    }

    private receiveFrom(stream: number, ppid: number, data: Buffer): void {
        if (stream !== channelStream) return;
        if (ppid === WEBRTC_PPID.DCEP) {
            if (data.length === 1 && data[0] === dataChannelAck) this.acknowledged.resolve();
            const label = labelOf(data);
            if (label !== null) this.opened.resolve(label);
        } else if (ppid === WEBRTC_PPID.STRING) this.deliver(data.toString("utf8"));
        else if (ppid === WEBRTC_PPID.BINARY) this.deliver(new Uint8Array(data.buffer, data.byteOffset, data.byteLength));
    }

    private deliver(message: Message): void {
        const reader = this.readers.shift();
        if (reader === undefined) this.messages.push(message);
        else reader(message);
    }
}

/** An address as both sides write it: IPv4 as itself, not mapped into IPv6, and IPv6 in lowercase. */
const plainAddress = (address: string) => (/^::ffff:\d+\.\d+\.\d+\.\d+$/i.test(address) ? address.slice(7) : address.toLowerCase());

/**
 * `local` when both ends of the nominated pair are host candidates, `internet` otherwise. A peer-reflexive remote
 * candidate, which ICE learns from a check that comes before the other side's description, counts as host when its IP is
 * one of the host candidates' in that description: no router changed it on the way. The IP, not the port: werift binds
 * each host candidate's socket to every interface, so a check leaves from the IP the route picks and that socket's port,
 * which may be another candidate's.
 */
export function pathOf(ice: Pick<Connection, "nominated">, remote: Remote): DirectPath {
    const pair = ice.nominated;
    if (pair === undefined || pair.localCandidate.type !== "host") return "internet";
    const { type, host } = pair.remoteCandidate;
    const described = remote.candidates.some((candidate) => candidate.type === "host" && plainAddress(candidate.host) === plainAddress(host));
    return type === "host" || (type === "prflx" && described) ? "local" : "internet";
}

/**
 * The worker's side: checks the pairs and nominates one, shakes hands as the DTLS client, starts SCTP and opens the
 * channel. Until it resolves, an abort of `signal` tears everything down; a failure does too.
 */
export async function connectAsWorker(ice: Connection, certificate: Certificate, remote: Remote, signal: AbortSignal): Promise<Link> {
    let link: Link | null = null;
    const teardown = () => (link === null ? closeIce(ice) : link.close(signal.reason));
    signal.addEventListener("abort", teardown, { once: true });
    try {
        await unlessAborted(meet(ice, remote), signal);
        await unlessAborted(ice.connect(), signal);
        ice.remoteIsLite = false;
        const transport = new IceDatagrams(ice, Promise.resolve());
        const dtls = new DtlsClient(dtlsOptions(transport, certificate, remote));
        const sctp = sctpOver(dtls, true);
        link = new Link(ice, remote, dtls, sctp);
        const handshake = handshakeOf(dtls);
        const established = establishedOf(sctp);
        for (const part of [handshake, established]) part.catch(() => {});
        await unlessAborted(link.until(Promise.all([dtls.connect(), handshake])), signal);
        await unlessAborted(link.until(sctp.start(sctpPort)), signal);
        await unlessAborted(link.until(established), signal);
        await unlessAborted(link.open(), signal);
        return link;
    } catch (error) {
        await teardown().catch(() => {});
        throw error;
    } finally {
        signal.removeEventListener("abort", teardown);
    }
}

/**
 * The client's side, ready from the start: ICE answers the worker's checks and runs its own, the DTLS server and SCTP
 * wait for the worker, and the channel opens when the worker opens it. `ready` settles when the channel is open or
 * something failed; whoever awaits it closes the link on failure.
 */
export async function acceptAsClient(ice: Connection, certificate: Certificate, remote: Remote): Promise<{ link: Link; ready: Promise<void> }> {
    await meet(ice, remote);
    const connected = ice.connect();
    const transport = new IceDatagrams(ice, connected.catch(() => {}));
    const dtls = new DtlsServer({ ...dtlsOptions(transport, certificate, remote), certificateRequest: true });
    const sctp = sctpOver(dtls, false);
    const link = new Link(ice, remote, dtls, sctp);
    const handshake = handshakeOf(dtls);
    const established = establishedOf(sctp);
    const ready = (async () => {
        await sctp.start(sctpPort);
        await link.until(connected);
        await link.until(handshake);
        await link.until(established);
        await link.accept();
    })();
    // Whoever awaits `ready` sees its failure; until then it isn't an unhandled rejection, nor are the parts it awaits.
    for (const part of [ready, connected, handshake, established]) part.catch(() => {});
    return { link, ready };
}
