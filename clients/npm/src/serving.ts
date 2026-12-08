// The client's side of a job's direct transfer (DESIGN.md, "Files"). It follows the job with `?serve=1` until the job
// ends, and answers what the worker holding it asks through the server: a direct connection, on which it hands over the
// job's input files and takes its loot into the loot folder; or, when no direct path is made, the input files put in the
// pool's store. It mirrors Taiverns.Client's JobServer.

import { setTimeout as delay } from "node:timers/promises";
import type { Sha256 } from "@taiverns/shared";
import { type Api, type Messages, TaivernsError } from "./api";
import { uploadFile } from "./files";
import { answer, type DirectAnswer, type DirectDescription, type DirectOptions } from "./transfer";

/** How long the client waits before it follows the job again, when its connection dropped before the job ended. */
const reconnectMs = 1000;

type Said = Record<string, unknown>;

const isObject = (value: unknown): value is Said => typeof value === "object" && value !== null && !Array.isArray(value);
const messageOf = (error: unknown) => (error instanceof Error ? error.message : String(error));

/** Serves the job until it ends or `signal` aborts; a dropped connection is opened again. It never rejects: what fails ends it. */
export async function serveJob(api: Api, jobId: string, inputs: ReadonlyMap<Sha256, Blob>, lootFolder: string, direct: DirectOptions, signal: AbortSignal): Promise<void> {
    const path = api.poolPath(`/jobs/${encodeURIComponent(jobId)}/events?serve=1`);
    const sessions = new AbortController();
    const running = new Set<Promise<void>>();
    try {
        while (!signal.aborted) {
            let messages: Messages;
            try {
                messages = await api.connect(path, signal);
            } catch (error) {
                if (signal.aborted) return;
                // The socket says nothing of why it was refused; the job itself does: no such job, or a key that may not serve it.
                const refused = await api.send<unknown>("GET", api.poolPath(`/jobs/${encodeURIComponent(jobId)}`), undefined, signal).then(() => false, (failed: unknown) => failed instanceof TaivernsError);
                if (refused) return;
                await delay(reconnectMs, undefined, { signal });
                continue;
            }
            try {
                for (let text = await messages.next(signal); text !== null; text = await messages.next(signal)) {
                    const message = parse(text);
                    if (message?.type === "end") return;
                    if (message?.type !== "signal" || !isObject(message.signal) || !Number.isInteger(message.attempt)) continue;
                    const send = (said: Said) => sendSignal(messages, jobId, message.attempt as number, said);
                    const session = answered(api, message.signal, send, inputs, lootFolder, direct, sessions.signal).catch(() => {});
                    running.add(session);
                    void session.finally(() => running.delete(session));
                }
            } finally {
                messages.close();
            }
            // The connection dropped before the job's end: it opens again, and its first event is the end if the job has ended meanwhile.
            await delay(reconnectMs, undefined, { signal });
        }
    } catch {
        // Stopped, or the job can't be followed: either way, nothing more to serve.
    } finally {
        // The job has ended, so the loot is in place: what a session still waits for won't come.
        sessions.abort();
        await Promise.allSettled(running);
    }
}

/** Answers one of the worker's signals: an offer of a direct connection, or a request to put input files in the store. */
async function answered(api: Api, said: Said, send: (said: Said) => void, inputs: ReadonlyMap<Sha256, Blob>, lootFolder: string, direct: DirectOptions, signal: AbortSignal): Promise<void> {
    if (said.type === "offer") await connect(said.session, said.description, send, inputs, lootFolder, direct, signal);
    else if (said.type === "upload") await upload(api, said.files, send, inputs, signal);
}

/** Answers the worker's offer, connects, and serves its requests until it closes the connection. */
async function connect(session: unknown, description: unknown, send: (said: Said) => void, inputs: ReadonlyMap<Sha256, Blob>, lootFolder: string, direct: DirectOptions, signal: AbortSignal): Promise<void> {
    let answering: DirectAnswer;
    try {
        answering = await answer(description as DirectDescription, direct);
    } catch (error) {
        send({ type: "refused", session, message: messageOf(error) });
        return;
    }
    try {
        send({ type: "answer", session, description: answering.description });
        const connection = await answering.connect(signal);
        try {
            await connection.serve((sha256) => {
                const file = inputs.get(sha256);
                return file === undefined ? null : { size: file.size, open: () => file.stream() };
            }, lootFolder, signal);
        } finally {
            await connection.close();
        }
    } finally {
        await answering.close();
    }
}

/** Puts the input files the worker asks for in the pool's store, and says whether they went. */
async function upload(api: Api, files: unknown, send: (said: Said) => void, inputs: ReadonlyMap<Sha256, Blob>, signal: AbortSignal): Promise<void> {
    const asked = Array.isArray(files) ? files : [];
    try {
        for (const sha256 of asked) {
            const file = typeof sha256 === "string" ? inputs.get(sha256) : undefined;
            if (file === undefined) throw new Error(`${JSON.stringify(sha256)} isn't one of the job's input files.`);
            await uploadFile(api, file, sha256 as Sha256, signal);
        }
    } catch (error) {
        if (!signal.aborted) send({ type: "notUploaded", message: messageOf(error) });
        return;
    }
    send({ type: "uploaded", files: asked });
}

function sendSignal(messages: Messages, jobId: string, attempt: number, signal: Said): void {
    try {
        messages.socket.send(JSON.stringify({ type: "signal", jobId, attempt, signal }));
    } catch {
        // The socket closed meanwhile; the worker hears the client is away.
    }
}

function parse(text: string): Said | null {
    try {
        const message: unknown = JSON.parse(text);
        return isObject(message) ? message : null;
    } catch {
        return null;
    }
}
