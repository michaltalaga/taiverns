// Hashes a file off the page's thread, so that the page stays smooth through a file of many GB (hashing.ts starts it).
// It is given a File, and answers with its progress, then its sha256 or why it couldn't.

import { hashBlob } from "./sha256";

export type HashMessage = { type: "progress"; hashedBytes: number } | { type: "done"; sha256: string } | { type: "failed"; message: string };

const answer = (message: HashMessage) => postMessage(message);

onmessage = async (event: MessageEvent<Blob>) => {
    try {
        answer({ type: "done", sha256: await hashBlob(event.data, (hashedBytes) => answer({ type: "progress", hashedBytes })) });
    } catch (error) {
        answer({ type: "failed", message: error instanceof Error ? error.message : String(error) });
    }
};
