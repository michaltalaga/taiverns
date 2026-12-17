// A store that fails for a moment is asked again before the server gives up: a gateway that timed out (HTTP 504), one
// too busy (503, 429), or a connection that broke. Microsoft Graph, Google Drive and S3 all say to retry such answers,
// after the Retry-After they give. Only a call that is safe to repeat and has no body to send again is repeated: a
// lookup, a download, a list or a delete.

import type { FetchLike } from "./s3-store";

/** Resolves once `ms` milliseconds have passed. */
export type Wait = (ms: number) => Promise<void>;

export const realWait: Wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/** A call is tried this many times in all. */
export const attemptsLimit = 4;
/** The wait before the second try; each next one waits twice as long as the one before. */
export const firstRetryMs = 500;
/** A store that asks to be left alone for longer than this gets its answer passed on, not a wait. */
export const longestRetryAfterMs = 10_000;

const transientStatuses = new Set([408, 429, 500, 502, 503, 504]);
const repeatableMethods = new Set(["GET", "HEAD", "DELETE"]);

/** `fetch`, with a call that is safe to repeat tried again while the store fails for a moment. */
export function retryTransient(fetch: FetchLike, wait: Wait): FetchLike {
    return async (request) => {
        if (!repeatableMethods.has(request.method) || request.body !== null) return fetch(request);
        for (let attempt = 1;; attempt++) {
            const last = attempt === attemptsLimit;
            let response: Response;
            try {
                response = await fetch(request.clone());
            } catch (error) {
                if (last || request.signal.aborted) throw error;
                await wait(backoffMs(attempt));
                continue;
            }
            if (last || !transientStatuses.has(response.status)) return response;
            const delay = retryAfterMs(response.headers.get("Retry-After")) ?? backoffMs(attempt);
            if (delay > longestRetryAfterMs) return response;
            await response.body?.cancel();
            await wait(delay);
        }
    };
}

function backoffMs(attempt: number): number {
    return firstRetryMs * 2 ** (attempt - 1);
}

/** A Retry-After in seconds; null for none, or for a date, which the providers don't send. */
function retryAfterMs(header: string | null): number | null {
    return header !== null && /^\d+$/.test(header.trim()) ? Number(header.trim()) * 1000 : null;
}
