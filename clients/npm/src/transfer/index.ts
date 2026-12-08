// Direct transfer (DESIGN.md, "Files"): a quest's inputs and loot go straight between the client and the worker, over a
// data-only WebRTC connection the two build from descriptions the server passes on. The worker offers, the client
// answers; a connect that fails or runs out of time is "no direct path", and the files go through the tAIvern's store.

import type { Connection } from "werift-ice";
import { DirectConnection } from "./connection";
import { candidateLine, type DirectDescription, parseDescription } from "./description";
import { DirectPathError } from "./errors";
import { acceptAsClient, type Certificate, closeIce, connectAsWorker, gather, type Link, newCertificate } from "./link";

export { DirectConnection, type DirectPath, type DirectSource, maxMessageBytes } from "./connection";
export type { DirectDescription } from "./description";
export { DirectPathError, DirectProtocolError, DirectRefusedError } from "./errors";

/** The STUN servers each side asks for its address as the internet sees it, as `host:port` (none: host candidates only), and how long a connect may take. */
export interface DirectOptions {
    stunServers: readonly string[];
    timeoutMs: number;
}

/** Cloudflare's STUN server, and 15 s for the whole connect. */
export const defaultDirectOptions: DirectOptions = { stunServers: ["stun.cloudflare.com:3478"], timeoutMs: 15_000 };

/** The worker's offer: its description, for the client, and the connect once the client's answer comes. */
export interface DirectOffer {
    readonly description: DirectDescription;
    /** Connects to the client that answered, once: a DirectPathError when there is no direct path within the options' timeout. */
    connect(answer: DirectDescription, signal?: AbortSignal): Promise<DirectConnection>;
    close(): Promise<void>;
}

/** The client's answer: its description, for the worker, and the connect that waits for the worker to come through. */
export interface DirectAnswer {
    readonly description: DirectDescription;
    /** Waits for the worker to connect and open the channel, once: a DirectPathError when it doesn't within the options' timeout. */
    connect(signal?: AbortSignal): Promise<DirectConnection>;
    close(): Promise<void>;
}

/** The worker's side: gathers candidates, makes a certificate, and describes them, for the client to answer. */
export async function offer(options: DirectOptions): Promise<DirectOffer> {
    const [ice, certificate] = await Promise.all([gather(true, options.stunServers), newCertificate()]);
    return new WorkerOffer(ice, certificate, options);
}

/** The client's side: answers the worker's offer, and from then on answers its checks and waits for its handshake. */
export async function answer(offer: DirectDescription, options: DirectOptions): Promise<DirectAnswer> {
    const remote = parseDescription(offer);
    const [ice, certificate] = await Promise.all([gather(false, options.stunServers), newCertificate()]);
    try {
        const { link, ready } = await acceptAsClient(ice, certificate, remote);
        return new ClientAnswer(describe(ice, certificate), link, ready, options);
    } catch (error) {
        await closeIce(ice);
        throw new DirectPathError("No direct path: the client's side couldn't start.", { cause: error });
    }
}

function describe(ice: Connection, certificate: Certificate): DirectDescription {
    return { ufrag: ice.localUsername, pwd: ice.localPassword, fingerprint: certificate.fingerprint, candidates: ice.localCandidates.map(candidateLine) };
}

/** The signal a connect runs under: the caller's, the timeout's, and the offer's or answer's own close. */
function connectSignal(timeoutMs: number, own: AbortSignal, signal: AbortSignal | undefined): AbortSignal {
    return AbortSignal.any([AbortSignal.timeout(timeoutMs), own, ...(signal === undefined ? [] : [signal])]);
}

/** What a connect rejects with: the caller's abort as it is, anything else as no direct path. */
function failureOf(error: unknown, timeoutMs: number, signal: AbortSignal | undefined): unknown {
    if (signal?.aborted === true) return signal.reason;
    if (error instanceof DirectPathError) return error;
    if (error instanceof DOMException && error.name === "TimeoutError") return new DirectPathError(`No direct path within ${timeoutMs / 1000} s.`, { cause: error });
    return new DirectPathError(`No direct path: ${error instanceof Error ? error.message : String(error)}`, { cause: error });
}

class WorkerOffer implements DirectOffer {
    readonly description: DirectDescription;
    private readonly closed = new AbortController();
    private connecting = false;

    constructor(private readonly ice: Connection, private readonly certificate: Certificate, private readonly options: DirectOptions) {
        this.description = describe(ice, certificate);
    }

    async connect(answer: DirectDescription, signal?: AbortSignal): Promise<DirectConnection> {
        if (this.connecting || this.closed.signal.aborted) throw new Error("An offer connects once.");
        this.connecting = true;
        try {
            return new DirectConnection(await connectAsWorker(this.ice, this.certificate, parseDescription(answer), connectSignal(this.options.timeoutMs, this.closed.signal, signal)));
        } catch (error) {
            await closeIce(this.ice);
            throw failureOf(error, this.options.timeoutMs, signal);
        }
    }

    /** Lets go of what the offer holds, and stops a connect still under way; a connection it made stays open. */
    async close(): Promise<void> {
        this.closed.abort(new DirectPathError("The offer was closed."));
        if (!this.connecting) await closeIce(this.ice);
    }
}

class ClientAnswer implements DirectAnswer {
    private readonly closed = new AbortController();
    private connecting = false;

    constructor(readonly description: DirectDescription, private readonly link: Link, private readonly ready: Promise<void>, private readonly options: DirectOptions) {}

    async connect(signal?: AbortSignal): Promise<DirectConnection> {
        if (this.connecting || this.closed.signal.aborted) throw new Error("An answer connects once.");
        this.connecting = true;
        const under = connectSignal(this.options.timeoutMs, this.closed.signal, signal);
        const onAbort = () => void this.link.close(under.reason);
        under.addEventListener("abort", onAbort, { once: true });
        try {
            await this.link.until(this.ready);
            return new DirectConnection(this.link);
        } catch (error) {
            await this.link.close(error);
            throw failureOf(under.aborted ? under.reason : error, this.options.timeoutMs, signal);
        } finally {
            under.removeEventListener("abort", onAbort);
        }
    }

    /** Lets go of what the answer holds, and stops a connect still under way; a connection it made stays open. */
    async close(): Promise<void> {
        this.closed.abort(new DirectPathError("The answer was closed."));
        if (!this.connecting) await this.link.close();
    }
}
