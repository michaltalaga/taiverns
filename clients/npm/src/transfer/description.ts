// The description each side sends the other through the server, in place of SDP: ICE's credentials, the fingerprint of
// the side's certificate, and every candidate it gathered.

import { createHash } from "node:crypto";
import { isIP } from "node:net";
import { Candidate } from "werift-ice";
import { DirectPathError } from "./errors";

/** One side's description: ICE's ufrag and password, the SHA-256 fingerprint of its certificate, and its candidates, each as `candidate:…`. */
export interface DirectDescription {
    ufrag: string;
    pwd: string;
    fingerprint: string;
    candidates: string[];
}

/** A description as this side uses it: the certificate's hash as bytes, and the candidates werift can pair. */
export interface Remote {
    ufrag: string;
    pwd: string;
    fingerprint: Buffer;
    candidates: Candidate[];
}

/** The fingerprint of a DER certificate as SDP writes it: `sha-256 `, then the 32 bytes of its SHA-256 in uppercase hex, joined by colons. */
export function fingerprintOf(certificate: Uint8Array): string {
    const hex = createHash("sha256").update(certificate).digest("hex").toUpperCase();
    return `sha-256 ${hex.replace(/(..)(?!$)/g, "$1:")}`;
}

/** The candidate as RTCIceCandidate.candidate writes it, without `a=`; with none of werift's own extensions, which only a restart would use. */
export function candidateLine(candidate: Candidate): string {
    const related = candidate.relatedAddress === undefined || candidate.relatedPort === undefined ? "" : ` raddr ${candidate.relatedAddress} rport ${candidate.relatedPort}`;
    return `candidate:${candidate.foundation} ${candidate.component} ${candidate.transport} ${candidate.priority} ${candidate.host} ${candidate.port} typ ${candidate.type}${related}`;
}

/**
 * The candidate a line names, with or without `a=` and `candidate:`; null for one this side can't use: one that doesn't
 * parse, one not over UDP, one of a type a description never carries, or one whose address is a name (mDNS) rather than an IP.
 */
export function parseCandidate(line: string): Candidate | null {
    const words = line.trim().replace(/^a=/, "").replace(/^candidate:/, "").split(/\s+/);
    if (words[6] !== "typ") return null;
    let candidate: Candidate;
    try {
        candidate = Candidate.fromSdp(words.join(" "));
    } catch {
        return null;
    }
    if (candidate.transport.toLowerCase() !== "udp" || !["host", "srflx"].includes(candidate.type) || isIP(candidate.host) === 0) return null;
    if (!Number.isInteger(candidate.port) || candidate.port <= 0 || candidate.port > 65535 || !Number.isSafeInteger(candidate.priority)) return null;
    // A generation is only for ICE restarts, which this doesn't do; werift would refuse a pair whose generation isn't its own.
    candidate.generation = undefined;
    candidate.ufrag = undefined;
    return candidate;
}

/** The description as this side uses it; a DirectPathError when it can't be used at all. */
export function parseDescription(description: DirectDescription): Remote {
    const { ufrag, pwd, fingerprint, candidates } = description as Partial<DirectDescription>;
    if (typeof ufrag !== "string" || ufrag === "" || typeof pwd !== "string" || pwd === "") throw new DirectPathError("No direct path: the other side's description has no ICE credentials.");
    const hash = typeof fingerprint === "string" ? /^sha-256\s+((?:[0-9a-f]{2}:){31}[0-9a-f]{2})$/i.exec(fingerprint.trim()) : null;
    if (hash === null) throw new DirectPathError("No direct path: the other side's description has no SHA-256 fingerprint.");
    const lines = Array.isArray(candidates) ? candidates.filter((line): line is string => typeof line === "string") : [];
    return { ufrag, pwd, fingerprint: Buffer.from(hash[1]!.replaceAll(":", ""), "hex"), candidates: lines.map(parseCandidate).filter((candidate) => candidate !== null) };
}
