// The theme's words, for what people see (DESIGN.md, "Words"): the API's plain values, as the dashboard says them.

import type { AccountRole, AttemptOutcome, JobState, KeptFor, ModelRef, Requirements, Role, WaitingReason, WorkerActivity } from "@taiverns/shared";
import type { PeonCounts } from "./peons";

/** How each state looks: its label, and the tone that colours it. */
export type Tone = "waiting" | "active" | "good" | "bad" | "quiet";

export const jobStates: Record<JobState, { label: string; tone: Tone; meaning: string }> = {
    queued: { label: "Waiting", tone: "waiting", meaning: "On the board, waiting for a peon to take it." },
    leased: { label: "Taken", tone: "active", meaning: "A peon took it and is getting ready." },
    running: { label: "In progress", tone: "active", meaning: "A peon is working on it." },
    succeeded: { label: "Done", tone: "good", meaning: "Finished; the loot is in." },
    failed: { label: "Failed", tone: "bad", meaning: "It ended without loot." },
    cancelled: { label: "Cancelled", tone: "quiet", meaning: "Called off before it finished." },
};

export const activities: Record<WorkerActivity, { label: string; tone: Tone; meaning: string }> = {
    working: { label: "On a quest", tone: "active", meaning: "Working on one of this tAIvern's quests." },
    idle: { label: "Idle", tone: "good", meaning: "Connected and waiting for a quest it can take." },
    busy: { label: "Busy", tone: "waiting", meaning: "Connected, but taking no quests here for now: on another tAIvern's quest, or between quests." },
    connecting: { label: "Connecting", tone: "quiet", meaning: "Connected, and hasn't said yet what it can run." },
    offline: { label: "Offline", tone: "quiet", meaning: "Not connected to this tAIvern." },
};

/** A tAIvern's peons in a line: on its quests, waiting for them, none connected, or none that has joined it. */
export function peonsLine({ joined, online, working }: PeonCounts): string {
    if (working > 0) return `${working} peon${working === 1 ? " is" : "s are"} on a quest`;
    if (online > 0) return "Peons are online and waiting";
    return joined === 0 ? "No peon has joined yet" : "No peon is online";
}

export const outcomes: Record<AttemptOutcome, { label: string; tone: Tone }> = {
    succeeded: { label: "Done", tone: "good" },
    failed: { label: "Failed", tone: "bad" },
    lost: { label: "Lost: the peon went quiet", tone: "bad" },
    timedOut: { label: "Timed out", tone: "bad" },
    cancelled: { label: "Cancelled", tone: "quiet" },
};

/** Each kind of key: what it is called, and what it is for. */
export const roles: Record<Role, { label: string; plural: string; meaning: string }> = {
    worker: { label: "Peon key", plural: "Peon keys", meaning: "A peon (the program that runs quests, on a machine with a GPU) uses it to take quests in your tAIverns." },
    client: { label: "Quest giver key", plural: "Quest giver keys", meaning: "An app, a project or an agent uses it to post quests to one tAIvern and collect the loot." },
    account: { label: "Account key", plural: "Account keys", meaning: "Acts for you: manages your keys and tAIverns. It is also a password you sign in with." },
};

/** Each role a user has: what it is called, and what it lets them do. */
export const accountRoles: Record<AccountRole, { label: string; meaning: string }> = {
    user: { label: "User", meaning: "Opens tAIverns, joins others, and makes their own keys." },
    admin: { label: "Admin", meaning: "Also makes users, sets their roles, and reaches every tAIvern, with their own account key." },
};

/** What a job needs of a peon's machine, in words: "a cuda or vulkan GPU with 8 GB, 16 GB of RAM". */
export function requirements(needs: Requirements): string | null {
    const parts: string[] = [];
    if (needs.gpu !== undefined || needs.vramGb !== undefined) {
        const backends = needs.gpu === undefined ? "" : `${needs.gpu.join(" or ")} `;
        parts.push(`a ${backends}GPU${needs.vramGb === undefined ? "" : ` with ${needs.vramGb} GB`}`);
    }
    if (needs.ramGb !== undefined) parts.push(`${needs.ramGb} GB of RAM`);
    return parts.length === 0 ? null : parts.join(", ");
}

/** Why a quest waits, in a sentence. */
export function waitingReason(reason: WaitingReason, kind: string, needs: Requirements, model: string | null = null): string {
    switch (reason) {
        case "noWorkers":
            return "No peon is online in this tAIvern.";
        case "noPlugin":
            return `No peon online can run ${kind} quests${model === null ? "" : ` with ${model}: none has the plugin it needs, at that version or newer`}.`;
        case "requirements":
            return `Peons that run ${kind} are online, but none has ${requirements(needs) ?? "what it needs"}.`;
        case "busy":
            return "Waiting for a free peon.";
        case "clientAway":
            return "Its files are with its quest giver, which isn't online to hand them to a peon.";
    }
}

/** What the kinds of quest people know of do, in plain words. Any other kind is shown as it is: kinds aren't the dashboard's to list. */
export const kindWords: Readonly<Record<string, string>> = {
    "image.generate": "Make pictures from a description",
    "image.edit": "Change a picture as asked",
    "image.embed": "Turn pictures into numbers, to find similar ones",
    "image.detect": "Find the objects in pictures, and where they are",
    "llm.chat": "Answer in a conversation",
    "mesh.generate": "Make 3D models",
    "mesh.reconstruct": "Make 3D models from pictures of every side",
    "mesh.rig": "Rig 3D models with a skeleton, for animation",
    "music.generate": "Make music from a description",
    "music.cover": "Make another version of a song",
    "sound.generate": "Make sound effects from a description",
    "speech.generate": "Read a script aloud, as an actor would",
    "video.render": "Make a film from its code",
    "test.echo": "Echo what it is given, for testing",
};

/** A model's name and version, as one label. */
export function versionLabel(model: ModelRef): string {
    return `${model.name} v${model.version}`;
}

export function ordinal(position: number): string {
    const tens = position % 100;
    const suffix = tens >= 11 && tens <= 13 ? "th" : (["th", "st", "nd", "rd"][position % 10] ?? "th");
    return `${position}${suffix}`;
}

/** Why a file of the tAIvern's bucket goes, or went: what kept it last. */
export const keptForWords: Record<KeptFor, string> = {
    input: "a quest's input",
    output: "a quest's loot",
    deleted: "a deleted quest's file",
    model: "a removed model version's file",
    unused: "nothing needed it",
};

/** When a file goes, a time after something: "30 days after it came", "an hour after the quest ends", or "as the quest ends". */
export function keptAfter(seconds: number, event: string): string {
    if (seconds === 0) return `as ${event}`;
    const units: [number, string][] = [[24 * 60 * 60, "day"], [60 * 60, "hour"], [60, "minute"], [1, "second"]];
    const [size, unit] = units.find(([size]) => seconds % size === 0)!;
    const count = seconds / size;
    return `${count === 1 ? (unit === "hour" ? "an" : "a") : count} ${unit}${count === 1 ? "" : "s"} after ${event}`;
}

/** The buttons over a picture shown large (components/lightbox.tsx), by what each does. */
export const lightboxTools = { zoomOut: "Zoom out", fit: "Fit to the window", zoomIn: "Zoom in", newTab: "Open in a new tab", close: "Close" };
