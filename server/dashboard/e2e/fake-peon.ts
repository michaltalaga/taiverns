// A fake peon behind its own page (workers/dotnet/Taiverns.Worker/Page/index.html), the page as it is: served as its watchdog serves
// it, on a port of its own, or asked over the dashboard's API (fake-server.ts). The peon has one plugin on and serves one
// tAIvern; it is fetching its quest's model for the quest in hand, and another model ahead.

import type { Json, PageAnswer, PageMethod, PageRequest } from "@taiverns/shared";
import { readFileSync } from "node:fs";
import { createServer, type IncomingMessage, type ServerResponse } from "node:http";
import type { AddressInfo } from "node:net";
import { picture } from "./picture";

const page = readFileSync(new URL("../../../workers/dotnet/Taiverns.Worker/Page/index.html", import.meta.url), "utf8");

const started = "2026-12-01T12:00:00.000Z";
/** The peon's clock, which the page counts from: a minute after it started. */
export const peonNow = "2026-12-01T12:01:00.000Z";
const gigabyte = 1024 ** 3;
const pool = "pool-1";

/** The quest in hand's model, and its file the peon is fetching. */
export const questModel = { name: "my-image-model", version: 2, size: 4 * gigabyte };
/** A model fetched ahead. */
export const otherModel = { name: "my-other-model", version: 1, size: 2 * gigabyte };

/** How far the peon is: how much of each model has come. */
export interface Progress {
    questModel: number;
    otherModel: number;
}

function state(progress: Progress) {
    return {
        watched: true,
        now: peonNow,
        startedAt: started,
        runs: 1,
        runningSince: started,
        restartAt: null,
        worker: {
            workerVersion: "1.0.0",
            server: "https://taiverns.example.test/",
            plugins: [{ name: "my-plugin", version: "1.2", kinds: ["image.generate"], roles: [] }],
            machine: { gpus: [{ name: "my-gpu", backends: ["cuda"], vramTotalGb: 24, vramFreeGb: 20 }], ramTotalGb: 32, ramFreeGb: 16 },
            pools: [{ pool, state: "connected", since: started }],
            job: {
                pool,
                id: "job-1",
                kind: "image.generate",
                attempt: 1,
                model: `${questModel.name}@${questModel.version}`,
                startedAt: started,
                phase: "downloading",
                phaseStartedAt: started,
                progress: null,
                download: { sha256: "a".repeat(64), role: "diffusion", bytes: progress.questModel, size: questModel.size },
            },
            loaded: null,
            cache: { usedBytes: progress.questModel + progress.otherModel, budgetBytes: 100 * gigabyte },
            cachedFiles: 2,
            engines: [],
            poolsNote: null,
        },
        jobs: [],
        crashes: [],
        logged: 0,
        engines: [],
        fetches: [{ pool, model: otherModel.name, version: otherModel.version, size: otherModel.size, bytes: progress.otherModel, phase: "fetching", since: started }],
        todos: [],
    };
}

const modelView = (model: typeof questModel, waiting: number) => ({ name: model.name, version: model.version, plugin: "my-plugin", pluginVersion: null, kinds: ["image.generate"], size: model.size, inCache: 0, here: false, waiting, lack: "modelNotCached" });

const setup = {
    plugins: [{ name: "my-plugin", version: "1.2", kinds: ["image.generate"], on: true, running: true, canRun: true, why: null, engine: null, unsafe: null }],
    pools: [{ pool, name: "My tAIvern", models: [modelView(questModel, 0), modelView(otherModel, 0)], waiting: 0, needs: [] }],
    chosen: true,
    applies: "onceIdle",
    downloadsModels: true,
    machine: { gpus: [{ name: "my-gpu", backends: ["cuda"], vramTotalGb: 24, vramFreeGb: 20 }], ramTotalGb: 32, ramFreeGb: 16 },
    cacheFolder: "/peon/cache",
};

/** A plugin the peon may have besides, off and unsafe, and why it is. */
export const unsafePlugin = { name: "my-unsafe-plugin", why: "Its quests are programs, so whoever posts one has their own code run on this computer. It takes quests only from private tAIverns that you own." };

/** An engine the peon's plugin may have, which has updates of its own: the release it is at, and the newer one that is out. */
export const updatedEngine = { name: "my-engine", release: "v1.0.0-1", newer: { release: "v1.1.0-1", size: gigabyte / 2 } };

const engineView = (release: string) => ({
    engine: updatedEngine.name,
    release,
    build: { name: "vulkan", label: "Vulkan", size: updatedEngine.newer.size },
    why: "for the my-gpu",
    ready: true,
    downloaded: 0,
    others: [],
    folder: `/peon/engines/my-plugin/${release}-vulkan`,
    own: false,
    update: release === updatedEngine.newer.release ? null : updatedEngine.newer,
});

/** The bytes that old model files take, where the peon has some. */
export const oldModelBytes = 3 * gigabyte;

/** A quest the peon ended, kept on its page: its one todo has a picture for its loot. */
export const endedQuest = { id: "job-0", attempt: 1, picture: "picture-1" };

const endedJob = { pool, id: endedQuest.id, kind: "image.generate", attempt: endedQuest.attempt, model: null, startedAt: "2026-12-01T11:58:00.000Z", endedAt: "2026-12-01T11:59:00.000Z", outcome: "done", reason: null };
const endedTodos = {
    pool,
    id: endedQuest.id,
    attempt: endedQuest.attempt,
    kind: endedJob.kind,
    version: 1,
    todos: [{ number: 1, input: { prompt: "a tavern by the road" }, files: [], inputs: [], loot: [{ id: endedQuest.picture, file: null, width: 1600, height: 1200 }], ended: true, seed: 7, error: null }],
};

const json = (value: unknown, status = 200): PageAnswer => ({ status, contentType: "application/json; charset=utf-8", body: Buffer.from(JSON.stringify(value)).toString("base64") });
const text = (value: string, status: number, contentType = "text/plain; charset=utf-8"): PageAnswer => ({ status, contentType, body: Buffer.from(value).toString("base64") });
const nothing = (status: number): PageAnswer => ({ status, contentType: null, body: "" });

/** What the page asks of a plugin. */
interface PluginChange {
    on?: boolean;
    revision?: string;
    warned?: boolean;
    release?: string;
}

/**
 * What a peon answers its page, wherever it is open: its page as it is, what it does at the progress given, and what is
 * asked of it, done. Its plugin's revision is the one that turning it on or off last gave it, and it refuses a change made
 * from another.
 */
export class FakePeon {
    /** What its page asked it to change, in order. */
    readonly changes: PageRequest[] = [];
    private pluginOn = true;
    private unsafePluginOn = false;
    /** The release of its plugin's engine; null for a plugin with none. */
    private engineRelease: string | null = null;
    private oldModelBytes = 0;
    /** Whether its tAIvern no longer answers, when what is old can't be told. */
    private cutOff = false;
    private revision = 1;

    constructor(private progress: Progress, private keepsEndedQuest = false, private hasUnsafePlugin = false) {}

    report(progress: Progress): void {
        this.progress = progress;
    }

    /** Gives its plugin an engine that a newer release is out for. */
    withUpdate(): this {
        this.engineRelease = updatedEngine.release;
        return this;
    }

    /** Leaves it files of models from before an update. */
    withOldModels(): this {
        this.oldModelBytes = oldModelBytes;
        return this;
    }

    /** Cuts it off from its tAIvern. */
    cutOffFromTavern(): void {
        this.cutOff = true;
    }

    /** Turns its plugin on or off, as from its page open elsewhere. */
    turn(on: boolean): void {
        this.pluginOn = on;
        this.revision += 1;
    }

    state() {
        const ended = this.keepsEndedQuest ? { jobs: [endedJob], todos: [{ id: endedQuest.id, attempt: endedQuest.attempt, version: endedTodos.version }] } : {};
        return { ...state(this.progress), ...ended };
    }

    answer(request: PageRequest): PageAnswer {
        const path = request.path.replace(/\?.*$/, "");
        if (request.method !== "GET") {
            this.changes.push(request);
            return this.change(request.method, path, request.body as PluginChange | null);
        }
        switch (path) {
            case "":
                return text(page, 200, "text/html; charset=utf-8");
            case "setup":
                return json({ ...setup, plugins: this.plugins(), oldModelBytes: this.cutOff ? null : this.oldModelBytes });
            case "updates":
                return json({ state: this.state(), log: request.path.endsWith("after=0") ? [{ number: 1, at: started, text: "The peon started." }] : [] });
            case `jobs/${endedQuest.id}/${endedQuest.attempt}`:
                return this.keepsEndedQuest ? json(endedTodos) : nothing(404);
            case `pictures/${endedQuest.picture}`:
                return { status: 200, contentType: "image/png", body: picture.toString("base64") };
            default:
                return nothing(404);
        }
    }

    private plugins() {
        const plugins = setup.plugins.map((plugin) => ({ ...plugin, on: this.pluginOn, running: this.pluginOn, revision: String(this.revision), engine: this.engineRelease === null ? null : engineView(this.engineRelease) }));
        const [safe] = plugins;
        if (!this.hasUnsafePlugin || safe === undefined) return plugins;
        return [...plugins, { ...safe, name: unsafePlugin.name, kinds: ["video.render"], on: this.unsafePluginOn, running: this.unsafePluginOn, revision: "1", unsafe: unsafePlugin.why }];
    }

    private change(method: string, path: string, body: PluginChange | null): PageAnswer {
        if (method === "DELETE" && path === `jobs/${endedQuest.id}`) {
            this.keepsEndedQuest = false;
            return nothing(204);
        }
        if (path === "plugins/my-plugin") {
            if (body?.revision !== String(this.revision)) return text("It was changed meanwhile.", 412);
            this.turn(body.on === true);
            return json({ started: false, message: "The peon starts again without it." });
        }
        if (path === "engines/my-plugin/update") {
            if (body?.release !== updatedEngine.newer.release) return text("It isn't offered.", 412);
            this.engineRelease = body.release;
            return json({ started: true, message: "The peon gets it." }, 202);
        }
        if (path === `plugins/${unsafePlugin.name}`) {
            if (body?.on === true && body.warned !== true) return text("It is unsafe.", 409);
            this.unsafePluginOn = body?.on === true;
            return json({ started: false, message: "The peon starts again." });
        }
        if (path === "models/remove-old") {
            if (this.cutOff) return text("Its tAIvern doesn't answer.", 409);
            this.oldModelBytes = 0;
            return json({ started: false, message: "3 GB freed." });
        }
        return path.startsWith("models/") ? json({ started: true, message: "The peon fetches it." }, 202) : nothing(404);
    }
}

export interface ServedPeon {
    peon: FakePeon;
    /** The page's address. */
    url: string;
    /** Sends the page the peon's state, as it is now. */
    report(progress: Progress): void;
    close(): Promise<void>;
}

/** Serves a fake peon's page as its watchdog does on its machine: a peon at the progress given, unless the test gives another. */
export async function startPeon(progress: Progress, peon = new FakePeon(progress)): Promise<ServedPeon> {
    const listeners = new Set<ServerResponse>();
    const send = (response: ServerResponse) => response.write(`event: state\ndata: ${JSON.stringify(peon.state())}\n\n`);
    const server = createServer((request, response) => void serve(request, response));
    const serve = async (request: IncomingMessage, response: ServerResponse) => {
        const path = (request.url ?? "/").slice(1);
        if (path !== "events") {
            const body = Buffer.concat(await request.toArray()).toString();
            const answer = peon.answer({ method: request.method as PageMethod, path, body: body === "" ? null : (JSON.parse(body) as Json) });
            response.writeHead(answer.status, answer.contentType === null ? {} : { "Content-Type": answer.contentType }).end(Buffer.from(answer.body, "base64"));
            return;
        }
        response.writeHead(200, { "Content-Type": "text/event-stream", "Cache-Control": "no-store" });
        listeners.add(response);
        request.on("close", () => listeners.delete(response));
        send(response);
    };
    await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
    const { port } = server.address() as AddressInfo;
    return {
        peon,
        url: `http://localhost:${port}/`,
        report: (progress) => {
            peon.report(progress);
            for (const listener of listeners) send(listener);
        },
        close: () => {
            for (const listener of listeners) listener.end();
            server.closeAllConnections();
            return new Promise((resolve) => server.close(() => resolve()));
        },
    };
}
