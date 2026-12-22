// A peon's own page inside the dashboard (CONTEXT.md, decision 84): the page comes from the peon, the same it serves on its
// machine, and runs in a sandboxed frame that has no origin, so it reaches neither the dashboard's session nor any address.
// What it needs it asks of the dashboard by messages (workers/dotnet/Taiverns.Worker/Page/index.html, "Where the page is
// open"), and the dashboard passes on what it asks of its peon, and of no other.

import { pageMethods, type PageAnswer, type PageRequest } from "@taiverns/shared";

/** What the framed page sends; each question with an id, which its answer names. */
export type FrameMessage =
    /** Something for its peon. */
    | ({ type: "request"; id: number } & PageRequest)
    /** A question for the user: a sandboxed frame can't open a dialog of its own. */
    | { type: "confirm"; id: number; question: string }
    /** How high the page is, whenever that changes. */
    | { type: "size"; height: number };

/** What the dashboard answers. */
export type FrameAnswer =
    | { type: "answer"; id: number; status: number; contentType: string | null; body: ArrayBuffer }
    /** The peon gave no answer, and why. */
    | { type: "unanswered"; id: number; message: string }
    | { type: "confirmed"; id: number; yes: boolean };

/** What the dashboard does for the framed page. */
export interface FrameHost {
    ask(request: PageRequest): Promise<PageAnswer>;
    confirm(question: string): boolean;
    resize(height: number): void;
}

/** The framed page's policy: its own script and styles, and pictures it was given the bytes of; nothing from the network. */
const policy = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: blob:";

/** The peon's page as the frame shows it: under the policy, which comes before anything of the page's. */
export function framedPage(html: string): string {
    return `<meta http-equiv="Content-Security-Policy" content="${policy}">${html}`;
}

/** Does what a message of the framed page asks; gives the answer to send back, or null where it takes none or isn't one of the page's. */
export async function answerFrame(message: unknown, host: FrameHost): Promise<FrameAnswer | null> {
    if (!isFrameMessage(message)) return null;
    switch (message.type) {
        case "size":
            host.resize(message.height);
            return null;
        case "confirm":
            return { type: "confirmed", id: message.id, yes: host.confirm(message.question) };
        case "request": {
            const { id, method, path, body } = message;
            try {
                const answer = await host.ask({ method, path, body: body ?? null });
                return { type: "answer", id, status: answer.status, contentType: answer.contentType, body: bytesOf(answer.body) };
            } catch (error) {
                return { type: "unanswered", id, message: error instanceof Error ? error.message : String(error) };
            }
        }
    }
}

function isFrameMessage(message: unknown): message is FrameMessage {
    if (typeof message !== "object" || message === null) return false;
    const fields = message as Record<string, unknown>;
    if (fields.type === "size") return typeof fields.height === "number" && Number.isFinite(fields.height);
    if (typeof fields.id !== "number") return false;
    if (fields.type === "confirm") return typeof fields.question === "string";
    return fields.type === "request" && typeof fields.path === "string" && (pageMethods as readonly unknown[]).includes(fields.method);
}

/** The bytes of a page's answer. */
function bytesOf(base64: string): ArrayBuffer {
    return Uint8Array.from(atob(base64), (character) => character.charCodeAt(0)).buffer;
}

/** The text of a page's answer. */
export function textOf(answer: PageAnswer): string {
    return new TextDecoder().decode(bytesOf(answer.body));
}
