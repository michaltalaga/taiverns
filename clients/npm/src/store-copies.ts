// The copies of a client's jobs' input files in the pool's store (DESIGN.md, "Files"; CONTEXT.md, decision 79). A job's
// files go to the store as soon as it is posted, while the client still hands them over directly: once there, the job
// needs nothing more of the client, which may go. It mirrors Taiverns.Client's StoreCopies.

import type { Sha256 } from "@taiverns/shared";
import type { Api } from "./api";
import { uploadFile } from "./files";

/** Uploads input files to the pool's store, one upload of a file at a time however many jobs or workers ask for it. */
export class StoreCopies {
    private readonly api: Api;
    private readonly signal: AbortSignal;
    private readonly uploading = new Map<Sha256, Promise<void>>();

    /** @param signal Stops every upload: the client closing. */
    constructor(api: Api, signal: AbortSignal) {
        this.api = api;
        this.signal = signal;
    }

    /**
     * Copies a job's input files to the store, one after another, until one fails or `stop` aborts. It never rejects: at a
     * pool with no store, or a store that failed, the job's files still go directly, and a worker that can't get them so
     * asks for them in the store again (`copy`).
     */
    async copyAll(inputs: ReadonlyMap<Sha256, Blob>, stop: AbortSignal): Promise<void> {
        try {
            for (const [sha256, file] of inputs) {
                if (stop.aborted) return;
                await this.copy(sha256, file);
            }
        } catch {
            // Left to direct transfer, as at a pool with no store.
        }
    }

    /** Copies a file to the store, unless it holds it already, or waits for the copy on its way. One that failed goes again when next asked for. */
    copy(sha256: Sha256, file: Blob): Promise<void> {
        const going = this.uploading.get(sha256);
        if (going !== undefined) return going;
        const upload = uploadFile(this.api, file, sha256, this.signal)
            .then(() => {})
            .finally(() => this.uploading.delete(sha256));
        this.uploading.set(sha256, upload);
        return upload;
    }
}
