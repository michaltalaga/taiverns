// A file picked from this computer for a model version: hashed as soon as it is picked, checked against what the tAIvern
// holds, and uploaded when the version is added, unless the tAIvern holds it already (DESIGN.md, "Adding a model").

import type { Sha256 } from "@taiverns/shared";

/** The work a local file needs done: hashing it, asking whether the tAIvern holds a hash, and uploading it. */
export interface LocalFileWork {
    hash(file: Blob, progress: (hashedBytes: number) => void, signal: AbortSignal): Promise<Sha256>;
    holds(sha256: Sha256): Promise<boolean>;
    /** Uploads unless the tAIvern holds it; returns whether the bytes went. */
    upload(file: Blob, sha256: Sha256, progress: (sentBytes: number) => void, signal: AbortSignal): Promise<boolean>;
}

/** Where a local file is: what the form shows, and whether the version can be added with it. */
export type LocalStage = "hashing" | "checking" | "toUpload" | "held" | "uploading" | "uploaded" | "failed" | "stopped";

export class LocalFile {
    sha256: Sha256 | null = null;
    hashedBytes = 0;
    /** Whether the tAIvern holds the file; null until it is known. */
    held: boolean | null = null;
    /** How much has gone up; null until the upload starts. */
    sentBytes: number | null = null;
    uploaded = false;
    error: Error | null = null;
    private readonly abort = new AbortController();
    private readonly listeners = new Set<() => void>();
    private working: "hashing" | "checking" | "uploading" | null = null;

    constructor(readonly file: File, private readonly work: LocalFileWork) {}

    get name(): string {
        return this.file.name;
    }

    get size(): number {
        return this.file.size;
    }

    get stage(): LocalStage {
        if (this.abort.signal.aborted) return "stopped";
        if (this.working !== null) return this.working;
        if (this.error !== null) return "failed";
        if (this.uploaded) return "uploaded";
        if (this.held === true) return "held";
        return this.sha256 === null ? "hashing" : "toUpload";
    }

    /** Whether nothing is under way: no hashing, checking or upload. */
    get idle(): boolean {
        return this.working === null;
    }

    onChange(listener: () => void): () => void {
        this.listeners.add(listener);
        return () => this.listeners.delete(listener);
    }

    /** Hashes the file, unless it is hashed, then asks whether the tAIvern holds it. A failure is kept in `error`, for `prepare` to try again. */
    async prepare(): Promise<void> {
        await this.step(async () => {
            if (this.sha256 === null) {
                this.working = "hashing";
                this.changed();
                this.sha256 = await this.work.hash(this.file, (hashedBytes) => {
                    this.hashedBytes = hashedBytes;
                    this.changed();
                }, this.abort.signal);
            }
            this.working = "checking";
            this.changed();
            this.held = await this.work.holds(this.sha256);
        });
    }

    /** Sends the file to the tAIvern's store, unless it went already or the tAIvern holds it; throws what went wrong, which `error` keeps too. */
    async upload(): Promise<void> {
        this.abort.signal.throwIfAborted();
        if (this.working !== null) throw new Error(`${this.name} is still being ${this.working === "hashing" ? "hashed" : this.working === "checking" ? "checked" : "uploaded"}.`);
        if (this.sha256 === null || this.held === null) {
            await this.prepare();
            if (this.error !== null) throw this.error;
        }
        if (this.uploaded) return;
        const sha256 = this.sha256!;
        await this.step(async () => {
            this.working = "uploading";
            this.sentBytes = 0;
            this.changed();
            const went = await this.work.upload(this.file, sha256, (sentBytes) => {
                this.sentBytes = sentBytes;
                this.changed();
            }, this.abort.signal);
            this.uploaded = went;
            if (!went) this.held = true;
        });
        if (this.error !== null) throw this.error;
    }

    /** Stops what is under way for good, as when the file is taken off the form. */
    stop(): void {
        this.abort.abort(new DOMException("The file was taken off the form.", "AbortError"));
        this.changed();
    }

    private async step(run: () => Promise<void>): Promise<void> {
        if (this.abort.signal.aborted || this.working !== null) return;
        this.error = null;
        try {
            await run();
        } catch (error) {
            if (!this.abort.signal.aborted) this.error = error instanceof Error ? error : new Error(String(error));
        } finally {
            this.working = null;
            this.changed();
        }
    }

    private changed(): void {
        for (const listener of this.listeners) listener();
    }
}
