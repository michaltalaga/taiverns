import { createHash } from "node:crypto";
import { createReadStream } from "node:fs";
import { mkdir, mkdtemp, readdir, readFile, rm, stat, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import type { Connection } from "werift-ice";
import { fingerprintOf, parseDescription } from "../src/transfer/description";
import { pathOf } from "../src/transfer/link";
import { answer, type DirectConnection, type DirectDescription, type DirectOptions, DirectPathError, DirectRefusedError, type DirectSource, offer } from "../src/transfer";
import { bytesOf } from "./fakes";

// Over this machine's own addresses, with no STUN server: nothing leaves it, and the path is the local one.
const options: DirectOptions = { stunServers: [], timeoutMs: 10_000 };

let folder: string;
let lootFolder: string;
const closing: (() => Promise<void>)[] = [];

beforeEach(async () => {
    folder = await mkdtemp(join(tmpdir(), "taiverns-transfer-"));
    lootFolder = join(folder, "loot");
    await mkdir(lootFolder);
});

afterEach(async () => {
    for (const close of closing.splice(0)) await close();
    await rm(folder, { recursive: true, force: true });
});

const sha256Of = (bytes: Uint8Array) => createHash("sha256").update(bytes).digest("hex");

/** The description as it arrives from the server: JSON, read back. */
const throughTheServer = (description: DirectDescription): DirectDescription => JSON.parse(JSON.stringify(description));

/** A file on disk with made-up bytes, and its sha256. */
async function fileOf(name: string, size: number, seed: number): Promise<{ path: string; sha256: string; size: number }> {
    const bytes = bytesOf(size, seed);
    const path = join(folder, name);
    await writeFile(path, bytes);
    return { path, sha256: sha256Of(bytes), size };
}

/** A worker and a client connected to each other, the descriptions passed between them as the server passes them. */
async function connected(): Promise<{ worker: DirectConnection; client: DirectConnection }> {
    const workerOffer = await offer(options);
    const clientAnswer = await answer(throughTheServer(workerOffer.description), options);
    closing.push(() => workerOffer.close(), () => clientAnswer.close());
    const [worker, client] = await Promise.all([workerOffer.connect(throughTheServer(clientAnswer.description)), clientAnswer.connect()]);
    closing.push(() => worker.close(), () => client.close());
    return { worker, client };
}

/** The client's inputs: the files it was given, each by its sha256. */
function inputsOf(...files: { path: string; sha256: string; size: number }[]): (sha256: string) => DirectSource | null {
    return (sha256) => {
        const file = files.find((candidate) => candidate.sha256 === sha256);
        return file === undefined ? null : { size: file.size, open: () => createReadStream(file.path) };
    };
}

describe("direct transfer", () => {
    it("gets an input from the client and puts loot back, each checked by its sha256, on the local path", { timeout: 30_000 }, async () => {
        const input = await fileOf("input.webp", 3_000_000, 1);
        const loot = await fileOf("loot.webp", 2_000_000, 2);
        const { worker, client } = await connected();
        const serving = client.serve(inputsOf(input), lootFolder);

        const destination = join(folder, "worker", "input.webp");
        await worker.get(input.sha256, destination);
        await worker.put(loot.sha256, loot.size, loot.path);
        await worker.close();
        await serving;

        expect(sha256Of(await readFile(destination))).toBe(input.sha256);
        expect(sha256Of(await readFile(join(lootFolder, loot.sha256)))).toBe(loot.sha256);
        expect([worker.path, client.path]).toEqual(["local", "local"]);
    });

    it("refuses a get of a file the client doesn't serve, and goes on", { timeout: 30_000 }, async () => {
        const input = await fileOf("input.webp", 50_000, 1);
        const other = bytesOf(1_000, 3);
        const { worker, client } = await connected();
        void client.serve(inputsOf(input), lootFolder);

        const destination = join(folder, "worker", "other.webp");
        await expect(worker.get(sha256Of(other), destination)).rejects.toBeInstanceOf(DirectRefusedError);
        await expect(stat(destination)).rejects.toThrow();
        await worker.get(input.sha256, join(folder, "worker", "input.webp"));
        expect(sha256Of(await readFile(join(folder, "worker", "input.webp")))).toBe(input.sha256);
    });

    it("refuses a put whose bytes don't have its sha256, and keeps none of them", { timeout: 30_000 }, async () => {
        const loot = await fileOf("loot.webp", 200_000, 2);
        const { worker, client } = await connected();
        void client.serve(inputsOf(), lootFolder);

        await expect(worker.put(sha256Of(bytesOf(10, 4)), loot.size, loot.path)).rejects.toBeInstanceOf(DirectRefusedError);
        expect(await readdir(lootFolder)).toEqual([]);
    });

    it("finds no direct path to a description without candidates", { timeout: 10_000 }, async () => {
        const workerOffer = await offer({ ...options, timeoutMs: 2_000 });
        closing.push(() => workerOffer.close());

        await expect(workerOffer.connect({ ...throughTheServer(workerOffer.description), candidates: [] })).rejects.toBeInstanceOf(DirectPathError);
    });

    it("finds no direct path when a certificate isn't the one the description vouches for, on either side", { timeout: 30_000 }, async () => {
        const workerOffer = await offer({ ...options, timeoutMs: 5_000 });
        const clientAnswer = await answer(throughTheServer(workerOffer.description), { ...options, timeoutMs: 5_000 });
        closing.push(() => workerOffer.close(), () => clientAnswer.close());
        const forged = { ...throughTheServer(clientAnswer.description), fingerprint: fingerprintOf(bytesOf(300, 5)) };

        const [worker, client] = await Promise.allSettled([workerOffer.connect(forged), clientAnswer.connect()]);

        expect(worker.status === "rejected" && worker.reason).toBeInstanceOf(DirectPathError);
        expect(client.status === "rejected" && client.reason).toBeInstanceOf(DirectPathError);
    });
});

describe("the path of a connection", () => {
    // The other side's description: one host candidate on its network, and the address a router gave it.
    const remote = parseDescription({
        ufrag: "abcd",
        pwd: "0123456789abcdef012345",
        fingerprint: fingerprintOf(bytesOf(300, 5)),
        candidates: ["candidate:1 1 udp 2130706431 192.0.2.7 50000 typ host", "candidate:2 1 udp 1694498815 198.51.100.9 61000 typ srflx raddr 192.0.2.7 rport 50000"],
    });
    /** ICE with the pair it nominated: this side's host candidate, and the other side's as given. */
    const nominating = (type: string, host: string, port: number) => ({ nominated: { localCandidate: { type: "host" }, remoteCandidate: { type, host, port } } }) as unknown as Pick<Connection, "nominated">;

    it("is local between host candidates, and through a router's address is the internet", () => {
        expect(pathOf(nominating("host", "192.0.2.7", 50000), remote)).toBe("local");
        expect(pathOf(nominating("srflx", "198.51.100.9", 61000), remote)).toBe("internet");
    });

    it("counts a peer-reflexive candidate as host when the other side described its IP as a host's, and only then", () => {
        expect(pathOf(nominating("prflx", "192.0.2.7", 50000), remote)).toBe("local");
        expect(pathOf(nominating("prflx", "::ffff:192.0.2.7", 50000), remote)).toBe("local");
        // From another of the other side's sockets: werift's listen on every interface, and send from the IP the route picks.
        expect(pathOf(nominating("prflx", "192.0.2.7", 50003), remote)).toBe("local");
        expect(pathOf(nominating("prflx", "198.51.100.9", 61000), remote)).toBe("internet");
        expect(pathOf(nominating("prflx", "203.0.113.4", 50000), remote)).toBe("internet");
    });
});
