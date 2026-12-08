// What a direct transfer fails with, apart from an abort.

/**
 * No direct path between the worker and the client: the connect failed or ran out of time, or the connection broke off
 * in the middle of a request. The files can still go through the tAIvern's store.
 */
export class DirectPathError extends Error {
    override readonly name = "DirectPathError";
}

/** The other side refused a request, with its reason: it has no such file, or the bytes it got didn't check out. */
export class DirectRefusedError extends Error {
    override readonly name = "DirectRefusedError";
}

/** The other side sent what the file protocol doesn't allow at that point; the connection can't go on after it. */
export class DirectProtocolError extends Error {
    override readonly name = "DirectProtocolError";
}
