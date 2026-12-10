// A quest giver's process, against the real server: it ends by itself once its quests have ended and its client is
// closed. The quest giver runs the client as built, which `npm run test:contract` builds first.

import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { connectionString, connectionStringVariable } from "@taiverns/shared";
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";
import { closeClients, type Peon, newPool, serverUrl } from "./harness";

/** How long the quest giver may take, from its start to its end, before the test stops it. */
const allowedMs = 30_000;

let folder: string;
const peons: Peon[] = [];

beforeAll(async () => {
    folder = await mkdtemp(join(tmpdir(), "taiverns-npm-process-"));
});

afterAll(async () => {
    await rm(folder, { recursive: true, force: true });
});

afterEach(() => {
    for (const peon of peons.splice(0)) peon.stop();
    closeClients();
});

describe("a quest giver's process", () => {
    it("ends by itself once its quests have ended and its client is closed", async () => {
        const { user, pool } = await newPool("a quest giver's process");
        // The peon's heartbeats keep the pool's Durable Object awake, as a busy tAIvern's do.
        peons.push(await user.startPeon(pool));
        const bytes = new TextEncoder().encode("an input picture, from a process of its own");
        const picture = join(folder, "picture.webp");
        await writeFile(picture, bytes);
        const key = await user.newKey("client", "a quest giver in a process of its own", pool);

        const ran = await run(fileURLToPath(new URL("quest-giver.mjs", import.meta.url)), connectionString(serverUrl, pool, key), builtClient(), picture, await mkdtemp(join(folder, "loot-")));

        expect(ran.ended, `The quest giver didn't end by itself within ${allowedMs} ms:\n${ran.errors}\n${ran.output}`).toBe(true);
        expect(ran.code, ran.errors).toBe(0);
        const said = JSON.parse(ran.output) as { states: string[]; loot: string };
        expect(said.states).toEqual(["succeeded", "succeeded"]);
        expect(new Uint8Array(Buffer.from(said.loot, "base64"))).toEqual(bytes);
    });
});

/** The client as built. */
function builtClient(): string {
    const built = fileURLToPath(new URL("../../dist/index.mjs", import.meta.url));
    if (!existsSync(built)) throw new Error("The client isn't built: run `npm run build -w @taiverns/client`, which `npm run test:contract` does first.");
    return built;
}

/** Runs a script with node, with a connection string in the variable the client reads it from, until it ends, or stops it after `allowedMs`: whether it ended by itself, its exit code, and what it said. */
function run(script: string, connection: string, ...args: string[]): Promise<{ ended: boolean; code: number | null; output: string; errors: string }> {
    const child = spawn(process.execPath, [script, ...args], { stdio: ["ignore", "pipe", "pipe"], env: { ...process.env, [connectionStringVariable]: connection } });
    let output = "";
    let errors = "";
    child.stdout.on("data", (chunk: Buffer) => (output += chunk.toString()));
    child.stderr.on("data", (chunk: Buffer) => (errors += chunk.toString()));
    let stopped = false;
    return new Promise((resolve, reject) => {
        const stop = setTimeout(() => {
            stopped = true;
            child.kill();
        }, allowedMs);
        child.once("error", reject);
        child.once("close", (code) => {
            clearTimeout(stop);
            resolve({ ended: !stopped, code, output, errors });
        });
    });
}
