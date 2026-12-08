// Hashing files the user picks, one at a time, each in a worker of its own (hash-worker.ts). One at a time, since the
// disk is what limits it: two files read at once take as long as one after the other, and both finish last.

import type { Sha256 } from "@taiverns/shared";
import type { HashMessage } from "./hash-worker";

/** Runs the tasks it is given one after another, each once the one before it has ended, however it ended. */
export function serially(): <T>(task: () => Promise<T>) => Promise<T> {
    let last: Promise<unknown> = Promise.resolve();
    return (task) => {
        const run = last.then(task, task);
        last = run.catch(() => undefined);
        return run;
    };
}

const queue = serially();

/** A file's sha256, hashed in a worker once the files before it are; aborting stops it, waiting or under way. */
export function hashFile(file: Blob, progress: (hashedBytes: number) => void, signal: AbortSignal): Promise<Sha256> {
    return queue(
        () =>
            new Promise<Sha256>((resolve, reject) => {
                if (signal.aborted) return reject(signal.reason);
                const worker = new Worker(new URL("./hash-worker.ts", import.meta.url), { type: "module" });
                const end = () => {
                    worker.terminate();
                    signal.removeEventListener("abort", aborted);
                };
                const aborted = () => {
                    end();
                    reject(signal.reason);
                };
                signal.addEventListener("abort", aborted);
                worker.onmessage = (event: MessageEvent<HashMessage>) => {
                    const message = event.data;
                    if (message.type === "progress") return progress(message.hashedBytes);
                    end();
                    if (message.type === "done") resolve(message.sha256);
                    else reject(new Error(`The file couldn't be read: ${message.message}`));
                };
                worker.onerror = (event) => {
                    end();
                    reject(new Error(`The file couldn't be hashed: ${event.message}`));
                };
                worker.postMessage(file);
            }),
    );
}
