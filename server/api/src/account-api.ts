// The server's calls to an account's provider, OneDrive's Graph or Google Drive's API, with the account's access
// token: a provider that can't be reached, or refuses, is a BoardError "storeUnreachable" saying what it answered, as a
// bucket's refusal is (s3-store.ts). Both answer a refusal as JSON, with `error.message`.

import { BoardError } from "./errors";
import type { FetchLike } from "./s3-store";

export class AccountApi {
    constructor(readonly provider: string, private readonly fetch: FetchLike, private readonly accessToken: string) {}

    /** One call, with the access token unless `anonymous`: to a link the provider made, which takes no key, and may refuse one. */
    async send(url: string, init: RequestInit, step: string, options: { anonymous?: boolean } = {}): Promise<Response> {
        const headers = new Headers(init.headers);
        if (options.anonymous !== true) headers.set("Authorization", `Bearer ${this.accessToken}`);
        try {
            return await this.fetch(new Request(url, { ...init, headers }));
        } catch (error) {
            throw new BoardError("storeUnreachable", `Couldn't reach ${this.provider} to ${step}: ${error instanceof Error ? error.message : String(error)}`);
        }
    }

    /** A call whose answer is JSON, refused unless it is 2xx. */
    async json<T>(url: string, init: RequestInit, step: string): Promise<T> {
        const response = await this.send(url, init, step);
        if (!response.ok) throw await this.refusal(step, response);
        return (await response.json()) as T;
    }

    /** What the provider answered, as a BoardError. */
    async refusal(step: string, response: Response): Promise<BoardError> {
        const text = await response.text().catch(() => "");
        let message: string | null = null;
        try {
            const error = (JSON.parse(text) as { error?: { message?: unknown } | string }).error;
            message = typeof error === "string" ? error : typeof error?.message === "string" ? error.message : null;
        } catch {
            // Not JSON: a proxy's page, say.
        }
        const detail = message === null ? "" : `, ${message.length > 200 ? `${message.slice(0, 200)}…` : message}`;
        return new BoardError("storeUnreachable", `${this.provider} refused to ${step}: HTTP ${response.status}${detail}.`);
    }
}

/** A part of an upload, as a Content-Range header says it: the bytes from `offset`, `length` of them, of a file of `size`. */
export function contentRange(offset: number, length: number, size: number): string {
    return `bytes ${offset}-${offset + length - 1}/${size}`;
}

/** The headers that ask for a range of a file's bytes; none for the whole file. */
export function rangeHeader(range: { offset: number; length: number } | null): Record<string, string> {
    return range === null ? {} : { Range: `bytes=${range.offset}-${range.offset + range.length - 1}` };
}
