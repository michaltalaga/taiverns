import type { ErrorCode, ErrorResponse } from "@taiverns/shared";

/** A refusal the caller can act on, with the code and message it gets back. */
export class BoardError extends Error {
    constructor(readonly code: ErrorCode, message: string) {
        super(message);
        this.name = "BoardError";
    }
}

const statuses: Record<ErrorCode, number> = {
    unauthorized: 401,
    forbidden: 403,
    notFound: 404,
    invalid: 400,
    conflict: 409,
    notLeased: 409,
    missingFiles: 400,
    hashMismatch: 400,
    tooLarge: 413,
    lengthRequired: 411,
    storeUnreachable: 400,
    storeNotOffered: 400,
    noStore: 409,
    gone: 410,
    tooMany: 429,
    workerAway: 503,
};

export function json(body: unknown, status = 200): Response {
    return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json; charset=utf-8" } });
}

export function errorResponse(code: ErrorCode, message: string): Response {
    const body: ErrorResponse = { error: { code, message } };
    return json(body, statuses[code]);
}

/** Turns a BoardError into its response; anything else is a fault of the server's and is thrown on. */
export function refusal(error: unknown): Response {
    if (error instanceof BoardError) return errorResponse(error.code, error.message);
    throw error;
}
