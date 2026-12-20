// A peon's own page (workers/dotnet/Taiverns.Worker/Page/index.html), served as its watchdog serves it, by a fake peon on a port of
// its own: the page as it is, its setup view, and its state at once and then each time a test sends it. The peon has one plugin on and
// serves one tAIvern; it is fetching its quest's model for the quest in hand, and another model ahead.

import { readFileSync } from "node:fs";
import { createServer, type ServerResponse } from "node:http";
import type { AddressInfo } from "node:net";

const page = readFileSync(new URL("../../../workers/dotnet/Taiverns.Worker/Page/index.html", import.meta.url));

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
    plugins: [{ name: "my-plugin", version: "1.2", kinds: ["image.generate"], on: true, running: true, canRun: true, why: null, engine: null }],
    pools: [{ pool, name: "My tAIvern", models: [modelView(questModel, 0), modelView(otherModel, 0)], waiting: 0, needs: [] }],
    chosen: true,
    applies: "onceIdle",
    downloadsModels: true,
    machine: { gpus: [{ name: "my-gpu", backends: ["cuda"], vramTotalGb: 24, vramFreeGb: 20 }], ramTotalGb: 32, ramFreeGb: 16 },
    cacheFolder: "/peon/cache",
};

export interface FakePeon {
    /** The page's address. */
    url: string;
    /** Sends the page the peon's state, as it is now. */
    report(progress: Progress): void;
    close(): Promise<void>;
}

/** Starts a fake peon, at the progress given. */
export async function startPeon(progress: Progress): Promise<FakePeon> {
    const listeners = new Set<ServerResponse>();
    let latest = progress;
    const send = (response: ServerResponse) => response.write(`event: state\ndata: ${JSON.stringify(state(latest))}\n\n`);
    const server = createServer((request, response) => {
        const path = new URL(request.url ?? "/", "http://localhost").pathname;
        if (path === "/") return response.writeHead(200, { "Content-Type": "text/html; charset=utf-8" }).end(page);
        if (path === "/setup") return response.writeHead(200, { "Content-Type": "application/json" }).end(JSON.stringify(setup));
        if (path !== "/events") return response.writeHead(404).end();
        response.writeHead(200, { "Content-Type": "text/event-stream", "Cache-Control": "no-store" });
        listeners.add(response);
        request.on("close", () => listeners.delete(response));
        send(response);
    });
    await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
    const { port } = server.address() as AddressInfo;
    return {
        url: `http://localhost:${port}/`,
        report: (progress) => {
            latest = progress;
            for (const listener of listeners) send(listener);
        },
        close: () => {
            for (const listener of listeners) listener.end();
            server.closeAllConnections();
            return new Promise((resolve) => server.close(() => resolve()));
        },
    };
}
