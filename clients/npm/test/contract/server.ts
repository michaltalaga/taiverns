// The contract tests' global setup: the real server, under `wrangler dev`, with a fresh state, set up by a first admin,
// and a lease of 3 seconds, as the .NET contract tests start it (workers/dotnet/tests/Taiverns.ContractTests/Server.cs).
// Set TAIVERNS_TEST_SERVER and ADMIN_KEY, an admin's account key, to run against a server already running instead; its lease
// should be as short. A bucket
// for pools' stores runs beside it: S3's API in memory (server/api/test/fake-s3-server.mjs); and OneDrive and Google Drive
// in memory (fake-accounts-server.mjs), which the server's apps sign pools' owners in to.

import { type ChildProcess, spawn, spawnSync } from "node:child_process";
import { existsSync } from "node:fs";
import { mkdtemp, rm } from "node:fs/promises";
import { createServer } from "node:net";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath } from "node:url";
import type { TestProject } from "vitest/node";

export const leaseSeconds = 3;

/** Files above 6 MiB go up in parts of 5 MiB, R2's smallest, so that small fake model files test them. */
export const singleUploadMaxBytes = 6 * 1024 * 1024;
export const uploadPartBytes = 5 * 1024 * 1024;

declare module "vitest" {
    export interface ProvidedContext {
        /** The server, an admin's account key, and the credentials of the bucket in memory, as `PUT /pools/{pool}/store` takes them. */
        taiverns: { url: string; adminKey: string; bucket: Record<string, string> };
    }
}

export default async function setup(project: TestProject): Promise<() => Promise<void>> {
    // Detached, as wrangler is below, so that it leads a process group of its own, which is what killTree stops outside Windows.
    const store = spawn(process.execPath, [join(repositoryRoot(), "server", "api", "test", "fake-s3-server.mjs")], { stdio: ["ignore", "pipe", "inherit"], detached: process.platform !== "win32" });
    const bucket = await firstLine(store, "The bucket in memory didn't start.");
    // OneDrive and Google Drive in memory, which the server's apps sign pools' owners in to.
    const accounts = spawn(process.execPath, [join(repositoryRoot(), "server", "api", "test", "fake-accounts-server.mjs")], { stdio: ["ignore", "pipe", "inherit"], detached: process.platform !== "win32" });
    const apps = await firstLine(accounts, "The accounts in memory didn't start.");
    const { TAIVERNS_TEST_SERVER, ADMIN_KEY } = process.env;
    if (TAIVERNS_TEST_SERVER !== undefined) {
        if (ADMIN_KEY === undefined) throw new Error("Set ADMIN_KEY with TAIVERNS_TEST_SERVER.");
        project.provide("taiverns", { url: TAIVERNS_TEST_SERVER, adminKey: ADMIN_KEY, bucket });
        return async () => {
            killTree(store);
            killTree(accounts);
        };
    }

    const server = join(repositoryRoot(), "server", "api");
    const [port, inspectorPort] = [await freePort(), await freePort()];
    const url = `http://127.0.0.1:${port}`;
    const state = await mkdtemp(join(tmpdir(), "taiverns-npm-contract-"));
    const vars = { LEASE_SECONDS: leaseSeconds, UPLOAD_SINGLE_MAX_BYTES: singleUploadMaxBytes, UPLOAD_PART_BYTES: uploadPartBytes, ...apps };
    // wrangler's own script, started with node: no shell on any system, so killing the tree stops workerd too.
    const args = [wranglerScript(server), "dev", "--ip", "127.0.0.1", "--port", String(port), "--inspector-port", String(inspectorPort), ...Object.entries(vars).flatMap(([name, value]) => ["--var", `${name}:${value}`]), "--persist-to", state, "--log-level", "warn", "--show-interactive-dev-session", "false"];
    const wrangler = spawn(process.execPath, args, { cwd: server, stdio: ["ignore", "pipe", "pipe"], detached: process.platform !== "win32" });
    let said = "";
    wrangler.stdout.on("data", (chunk: Buffer) => (said += chunk.toString()));
    wrangler.stderr.on("data", (chunk: Buffer) => (said += chunk.toString()));

    const stop = async () => {
        killTree(store);
        killTree(accounts);
        killTree(wrangler);
        // The kill returns before workerd is gone, and on Windows its files can't be deleted while it holds them.
        for (let tries = 0; tries < 20; tries++) {
            try {
                await rm(state, { recursive: true, force: true });
                return;
            } catch {
                await delay(250);
            }
        }
    };

    const deadline = Date.now() + 3 * 60 * 1000;
    while (Date.now() < deadline && wrangler.exitCode === null) {
        try {
            if ((await fetch(`${url}/me`)).status === 401) {
                project.provide("taiverns", { url, adminKey: await setUp(url), bucket });
                return stop;
            }
        } catch {
            // Not listening yet.
        }
        await delay(500);
    }
    await stop();
    throw new Error(`wrangler dev didn't start:\n${said}`);
}

/** The first line a process prints, as JSON: the stores in memory print what a server needs to use them. */
function firstLine(child: ChildProcess & { stdout: NodeJS.ReadableStream }, failure: string): Promise<Record<string, string>> {
    return new Promise((resolve, reject) => {
        let line = "";
        child.stdout.on("data", (chunk: Buffer) => {
            line += chunk.toString();
            if (line.includes("\n")) resolve(JSON.parse(line.split("\n")[0]!) as Record<string, string>);
        });
        child.once("exit", () => reject(new Error(failure)));
    });
}

/** Sets the fresh server up, as its first admin does, and gives that admin's account key. */
async function setUp(url: string): Promise<string> {
    const response = await fetch(`${url}/setup`, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ name: "the contract tests' admin", email: "admin@example.test" }) });
    if (response.status !== 201) throw new Error(`The server wasn't set up: ${response.status} ${await response.text()}`);
    return ((await response.json()) as { key: { secret: string } }).key.secret;
}

function killTree(child: ChildProcess): void {
    if (child.pid === undefined || child.exitCode !== null) return;
    if (process.platform === "win32") spawnSync("taskkill", ["/PID", String(child.pid), "/T", "/F"], { stdio: "ignore" });
    else process.kill(-child.pid, "SIGKILL");
}

function freePort(): Promise<number> {
    return new Promise((resolve, reject) => {
        const listener = createServer();
        listener.once("error", reject);
        listener.listen(0, "127.0.0.1", () => {
            const { port } = listener.address() as { port: number };
            listener.close(() => resolve(port));
        });
    });
}

function repositoryRoot(): string {
    for (let folder = dirname(fileURLToPath(import.meta.url)); folder !== dirname(folder); folder = dirname(folder)) if (existsSync(join(folder, "server", "api", "wrangler.jsonc"))) return folder;
    throw new Error("The repository's root, with server/api/wrangler.jsonc, is not above the tests.");
}

function wranglerScript(from: string): string {
    for (let folder = resolve(from); folder !== dirname(folder); folder = dirname(folder)) {
        const script = join(folder, "node_modules", "wrangler", "bin", "wrangler.js");
        if (existsSync(script)) return script;
    }
    throw new Error("wrangler is not installed: run `npm ci` at the top of the repository.");
}
