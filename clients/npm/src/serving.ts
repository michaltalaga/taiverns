// The client's side of a job's direct transfer (DESIGN.md, "Files"). It follows the job, serving it, on the client's
// connection to the pool until the job ends, and answers what the worker holding it asks through the server: a direct
// connection, on which it hands over the job's input files and takes its loot into the loot folder; or, when no direct
// path is made, the input files put in the pool's store. Meanwhile it copies the input files to the store, so that the job
// outlives the client (`StoreCopies`). It mirrors Taiverns.Client's JobServer.

import type { ClientEvent, Json, Sha256 } from "@taiverns/shared";
import { type Api, TaivernsError } from "./api";
import type { Following } from "./following";
import type { StoreCopies } from "./store-copies";
import { answer, type DirectAnswer, type DirectDescription, type DirectOptions } from "./transfer";

type Said = Record<string, unknown>;

const isObject = (value: unknown): value is Said => typeof value === "object" && value !== null && !Array.isArray(value);
const messageOf = (error: unknown) => (error instanceof Error ? error.message : String(error));

/**
 * Serves the job until it ends or `signal` aborts, following it on the client's connection, which opens again should it
 * drop, and copies its input files to the pool's store meanwhile. It never rejects: what fails ends it.
 */
export async function serveJob(following: Following, api: Api, copies: StoreCopies, jobId: string, inputs: ReadonlyMap<Sha256, Blob>, lootFolder: string, direct: DirectOptions, signal: AbortSignal): Promise<void> {
    const sessions = new AbortController();
    const running = new Set<Promise<void>>();
    let stop = () => {};
    const stopped = new Promise<void>((resolve) => (stop = resolve));
    const event = (event: ClientEvent) => {
        // Ended, or the server won't let this key follow it: either way, nothing more to serve.
        if (event.type === "end" || event.type === "error") stop();
        if (event.type !== "signal" || !isObject(event.signal) || !Number.isInteger(event.attempt)) return;
        const { attempt } = event;
        const session = answered(copies, event.signal, (said) => following.signal(jobId, attempt, said as Json), inputs, lootFolder, direct, sessions.signal).catch(() => {});
        running.add(session);
        void session.finally(() => running.delete(session));
    };
    // The socket says nothing of why it was refused; the job itself does: no such job, or a key that may no longer serve it.
    const connectFailed = () => void api.send<unknown>("GET", api.poolPath(`/jobs/${encodeURIComponent(jobId)}`), undefined, signal).then(() => {}, (failed: unknown) => failed instanceof TaivernsError && stop());
    signal.addEventListener("abort", stop, { once: true });
    if (signal.aborted) stop();
    const leave = following.follow(jobId, { serve: true, event, connectFailed });
    void copies.copyAll(inputs, sessions.signal);
    try {
        await stopped;
    } finally {
        signal.removeEventListener("abort", stop);
        leave();
        // The job has ended, so the loot is in place: what a session still waits for won't come.
        sessions.abort();
        await Promise.allSettled(running);
    }
}

/** Answers one of the worker's signals: an offer of a direct connection, or a request to put input files in the store. */
async function answered(copies: StoreCopies, said: Said, send: (said: Said) => void, inputs: ReadonlyMap<Sha256, Blob>, lootFolder: string, direct: DirectOptions, signal: AbortSignal): Promise<void> {
    if (said.type === "offer") await connect(said.session, said.description, send, inputs, lootFolder, direct, signal);
    else if (said.type === "upload") await upload(copies, said.files, send, inputs, signal);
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
            await connection.serve(
                (sha256) => {
                    const file = inputs.get(sha256);
                    return file === undefined ? null : { size: file.size, open: () => file.stream() };
                },
                lootFolder,
                signal,
            );
        } finally {
            await connection.close();
        }
    } finally {
        await answering.close();
    }
}

/** Puts the input files the worker asks for in the pool's store, or waits for their copies on the way, and says whether they went. */
async function upload(copies: StoreCopies, files: unknown, send: (said: Said) => void, inputs: ReadonlyMap<Sha256, Blob>, signal: AbortSignal): Promise<void> {
    const asked = Array.isArray(files) ? files : [];
    try {
        for (const sha256 of asked) {
            const file = typeof sha256 === "string" ? inputs.get(sha256) : undefined;
            if (file === undefined) throw new Error(`${JSON.stringify(sha256)} isn't one of the job's input files.`);
            await copies.copy(sha256 as Sha256, file);
        }
    } catch (error) {
        if (!signal.aborted) send({ type: "notUploaded", message: messageOf(error) });
        return;
    }
    if (!signal.aborted) send({ type: "uploaded", files: asked });
}
