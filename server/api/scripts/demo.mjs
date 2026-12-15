// Fills a running server with a demo, to look at the dashboard with: two users, their tAIverns, quest givers and
// peons, finished quests with loot and tags, a failed and a cancelled one, quests that wait for different reasons, and a peon
// that keeps working through the queue while a quest giver keeps posting. Fake peons and fake loot: no GPU needed.
//
//   npx wrangler dev                   (in server/api/)
//   npm run demo -w @taiverns/server   (from the repository's root), then open the address it prints
//
// It runs until stopped (Ctrl+C). TAIVERNS_TEST_SERVER (default http://localhost:8787) and ADMIN_KEY, an admin's account key (by default it sets
// a fresh server up), say where and how. Each run adds new users: restart `wrangler dev` with a clean .wrangler/ to start over.
// The lab's store is a bucket in memory (test/fake-s3-server.mjs), which holds its quests' inputs and loot, pictures the
// dashboard shows: the script starts it on 127.0.0.1, where the server must reach it, as one under `wrangler dev` on the
// same machine does, and stops it when it ends, its files with it.

import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import { fileURLToPath } from "node:url";
import { crc32, deflateSync } from "node:zlib";

const server = process.env.TAIVERNS_TEST_SERVER ?? "http://localhost:8787";
const adminKey = process.env.ADMIN_KEY ?? (await setUp());

/** Sets a fresh server up, as its first admin does, and gives that admin's account key, which is their password. */
async function setUp() {
    const response = await fetch(`${server}/setup`, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ name: "Admin", email: "admin@example.test" }) });
    if (response.status === 409) throw new Error("The server is set up already: set ADMIN_KEY to an admin's account key.");
    if (!response.ok) throw new Error(`POST /setup: ${response.status} ${await response.text()}`);
    const { key } = await response.json();
    console.log(`Set the server up: sign in as admin@example.test, with the password ${key.secret}`);
    return key.secret;
}

const sleep = (milliseconds) => new Promise((resolve) => setTimeout(resolve, milliseconds));

async function call(method, path, key, body) {
    const response = await fetch(server + path, { method, headers: { Authorization: `Bearer ${key}`, ...(body === undefined ? {} : { "Content-Type": "application/json" }) }, body: body === undefined ? undefined : JSON.stringify(body) });
    const text = await response.text();
    if (!response.ok) throw new Error(`${method} ${path}: ${response.status} ${text}`);
    return text === "" ? null : JSON.parse(text);
}

async function upload(poolId, key, bytes) {
    const sha256 = createHash("sha256").update(bytes).digest("hex");
    const asked = await call("POST", `/pools/${poolId}/files`, key, { sha256, size: bytes.length });
    for (const part of asked.upload?.parts ?? []) {
        const response = await fetch(part.url, { method: part.method, headers: part.headers, body: bytes.subarray(part.offset, part.offset + part.length) });
        if (!response.ok) throw new Error(`Upload: ${response.status} ${await response.text()}`);
    }
    // The plan's end: the pool holds the file once the store has its bytes. The files here go in one part, whose end takes no body.
    if (asked.upload) {
        const { method, url, headers } = asked.upload.complete;
        const response = await fetch(url, { method, headers });
        if (!response.ok) throw new Error(`Upload's end: ${response.status} ${await response.text()}`);
    }
    return sha256;
}

/** Starts the bucket in memory, and gives its credentials, as `PUT /pools/{pool}/store` takes them, once it listens. */
async function startBucket() {
    const bucket = spawn(process.execPath, [fileURLToPath(new URL("../test/fake-s3-server.mjs", import.meta.url))], { stdio: ["ignore", "pipe", "inherit"] });
    // Stopped however the script ends: Ctrl+C, a failure, or its end.
    process.on("exit", () => bucket.kill());
    for (const signal of ["SIGINT", "SIGTERM"]) process.on(signal, () => process.exit(130));
    return new Promise((resolve, reject) => {
        let said = "";
        bucket.stdout.on("data", (chunk) => {
            said += chunk.toString();
            if (said.includes("\n")) resolve(JSON.parse(said.split("\n")[0]));
        });
        bucket.once("exit", () => reject(new Error("The bucket in memory didn't start.")));
    });
}

/** Uploads a JSON document, a todo's input or output, and gives it as the board names it: by sha256 and size. */
async function uploadDocument(poolId, key, value) {
    const bytes = new TextEncoder().encode(JSON.stringify(value));
    return { sha256: await upload(poolId, key, bytes), size: bytes.length };
}

// ---------------------------------------------------------------------------------------------------------------------
// Pictures, drawn here so that the loot has something to show: a PNG from a function of each pixel.

function png(width, height, pixel) {
    const rows = Buffer.alloc((width * 3 + 1) * height);
    for (let y = 0; y < height; y++) {
        rows[y * (width * 3 + 1)] = 0;
        for (let x = 0; x < width; x++) rows.set(pixel(x / width, y / height).map((value) => Math.max(0, Math.min(255, Math.round(value)))), y * (width * 3 + 1) + 1 + x * 3);
    }
    const chunk = (type, data) => {
        const length = Buffer.alloc(4);
        length.writeUInt32BE(data.length);
        const body = Buffer.concat([Buffer.from(type, "ascii"), data]);
        const crc = Buffer.alloc(4);
        crc.writeUInt32BE(crc32(body));
        return Buffer.concat([length, body, crc]);
    };
    const header = Buffer.alloc(13);
    header.writeUInt32BE(width, 0);
    header.writeUInt32BE(height, 4);
    header.set([8, 2, 0, 0, 0], 8);
    return Buffer.concat([Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), chunk("IHDR", header), chunk("IDAT", deflateSync(rows)), chunk("IEND", Buffer.alloc(0))]);
}

/** A hillside under a sky: the photo a quest giver sends. */
function photo() {
    return png(256, 192, (x, y) => {
        const hill = 0.62 + 0.08 * Math.sin(x * 7) + 0.05 * Math.sin(x * 17 + 1);
        if (y < hill) return [90 + 120 * y, 150 + 80 * y, 235 - 40 * y];
        return [60 + 40 * Math.sin(x * 40), 120 + 50 * (y - hill), 60];
    });
}

/** The same hillside, softened into colour washes, different for each seed: the loot. */
function painting(seed) {
    const hue = (seed % 7) / 7;
    return png(256, 192, (x, y) => {
        const wash = Math.sin((x + y) * 9 + seed) * 18 + Math.sin(x * 23 - y * 5) * 10;
        const hill = 0.6 + 0.1 * Math.sin(x * 6 + seed);
        const sky = [250 - 60 * y + wash, 205 - 30 * y + 40 * hue + wash, 160 + 60 * y - 50 * hue];
        const land = [120 + 70 * hue + wash, 150 - 30 * hue + wash, 90 + wash];
        return y < hill ? sky : land;
    });
}

// ---------------------------------------------------------------------------------------------------------------------
// A fake peon over the WebSocket, as the real one will speak.

class Peon {
    /** `mode` says what it does when free: "work" takes quests, "idle" waits for one it can run, "busy" takes none (it serves another tAIvern). */
    constructor(name, poolId, key, registration, mode) {
        this.name = name;
        this.poolId = poolId;
        this.key = key;
        this.registration = registration;
        this.mode = mode;
        this.received = [];
        this.waiters = [];
        this.job = null;
        this.loadedFiles = registration.loadedFiles;
    }

    /** Connects and registers; reconnects whenever the connection drops, as when `wrangler dev` reloads. */
    async connect() {
        for (;;) {
            try {
                await this.open();
                return;
            } catch {
                await sleep(1000);
            }
        }
    }

    async open() {
        const socket = new WebSocket(`${server.replace(/^http/, "ws")}/pools/${this.poolId}/workers/connect`, { headers: { Authorization: `Bearer ${this.key}` } });
        socket.addEventListener("message", (event) => this.deliver(JSON.parse(event.data)));
        await new Promise((resolve, reject) => {
            socket.addEventListener("open", resolve, { once: true });
            socket.addEventListener("error", () => reject(new Error(`${this.name} couldn't connect.`)), { once: true });
        });
        this.socket = socket;
        socket.addEventListener("close", () => {
            clearInterval(this.heartbeats);
            setTimeout(() => void this.reconnect(), 1000);
        });
        this.send({ type: "register", protocol: 2, ...this.registration, loadedFiles: this.loadedFiles });
        await this.expect("registered");
        this.heartbeats = setInterval(() => this.heartbeat(), 10_000);
    }

    /** Back after a drop: it goes on with its quest, if it has one, and otherwise says again what it does. */
    async reconnect() {
        await this.connect();
        if (this.mode === "busy") this.send({ type: "busy" });
        else if (this.job === null) this.send({ type: "ready" });
        else this.heartbeat();
    }

    send(message) {
        if (this.socket.readyState === WebSocket.OPEN) this.socket.send(JSON.stringify(message));
    }

    /** Hands a message to whoever waits for its type; keeps it for later otherwise. Acks nobody waits for are dropped. */
    deliver(message) {
        const index = this.waiters.findIndex((waiter) => waiter.types.includes(message.type));
        if (index >= 0) this.waiters.splice(index, 1)[0].resolve(message);
        else if (message.type === "error") console.error(`${this.name}: ${message.message}`);
        else if (message.type === "offer" || message.type === "cancel") this.received.push(message);
    }

    expect(...types) {
        const index = this.received.findIndex((message) => types.includes(message.type));
        if (index >= 0) return Promise.resolve(this.received.splice(index, 1)[0]);
        return new Promise((resolve) => this.waiters.push({ types, resolve }));
    }

    heartbeat(progress = null) {
        const free = this.registration.machine;
        this.send({ type: "heartbeat", job: this.job === null ? null : { id: this.job.id, attempt: this.job.attempt, progress }, loadedFiles: this.loadedFiles, freeMemory: { ramGb: free.ramFreeGb, vramGb: free.gpus.map((gpu) => gpu.vramFreeGb) } });
    }

    /** Says it is free, and waits for a quest. */
    async take() {
        this.send({ type: "ready" });
        const message = await this.expect("offer");
        this.job = message.job;
        return this.job;
    }

    async idle() {
        this.send({ type: "ready" });
        await this.expect("waiting", "offer");
    }

    async busy() {
        this.send({ type: "busy" });
        await this.expect("busyAck");
    }

    /** Works through each of a quest's todos in steps, then hands in a painting for each as its loot. */
    async run(steps, stepMs, stage = "denoise") {
        const job = this.job;
        const todos = job.todos.length;
        this.loadedFiles = job.model?.files.map((file) => file.sha256) ?? [];
        this.heartbeat({ stage: "load", step: null, steps: null, message: `loading ${job.model?.name ?? "the plugin"}`, preview: null, todo: null, todos });
        await sleep(stepMs);
        const results = [];
        try {
            for (let todo = 1; todo <= todos; todo++) {
                for (let step = 1; step <= steps; step++) {
                    this.heartbeat({ stage, step, steps, message: null, preview: null, todo, todos });
                    await sleep(stepMs);
                }
                const seed = 1000 + Math.floor(Math.random() * 9000);
                const loot = await upload(this.poolId, this.key, painting(seed));
                const output = await uploadDocument(this.poolId, this.key, { output: { width: 256, height: 192 }, seed, parameters: { steps, cfg: 4.5, sampler: "euler", width: 256, height: 192 } });
                results.push({ output, files: [loot], error: null });
            }
            const record = { plugin: "stable-diffusion-cpp", pluginVersion: "1.0.0", workerVersion: "0.1.0", model: job.model === null ? null : { id: `${job.model.name}@${job.model.version}`, files: job.model.files.map((file) => file.sha256) }, timings: { load: stepMs, run: todos * steps * stepMs } };
            await call("POST", `/pools/${this.poolId}/jobs/${job.id}/done`, this.key, { attempt: job.attempt, result: { todos: results }, record });
        } catch (error) {
            console.error(`${this.name}: ${error.message}`);
        }
        this.job = null;
    }

    async fail(message) {
        const job = this.job;
        await sleep(800);
        await call("POST", `/pools/${this.poolId}/jobs/${job.id}/failed`, this.key, { attempt: job.attempt, error: { code: "badInput", message, retryable: false }, record: { plugin: "stable-diffusion-cpp", pluginVersion: "1.0.0", workerVersion: "0.1.0", model: null, timings: { read: 40 } } });
        this.job = null;
    }
}

const gpu = (name, vram, free) => ({ name, backends: ["cuda", "vulkan"], vramTotalGb: vram, vramFreeGb: free });
// What each fake plugin says of its models' files, as a plugin does (IPlugin.Roles): narrow patterns before wide ones.
const imageRoles = [
    { role: "vae", about: "Turns what the model makes into a picture (the VAE).", required: false, patterns: ["*vae*.safetensors", "*vae*.gguf", "vae/*.safetensors", "ae.safetensors"] },
    { role: "text-encoder", about: "Reads the description (the text encoder).", required: false, patterns: ["*text_encoder*.safetensors", "*text-encoder*.safetensors", "text_encoder*/*.safetensors", "*t5*.safetensors", "*t5*.gguf", "*clip*.safetensors"] },
    { role: "diffusion", about: "The model itself.", required: true, patterns: ["*.safetensors", "*.gguf", "*.ckpt"] },
];
const imagePlugin = { name: "stable-diffusion-cpp", version: "1.0.0", kinds: ["image.generate", "image.edit"], roles: imageRoles };
const embedPlugin = { name: "onnx", version: "1.0.0", kinds: ["image.embed"], roles: [{ role: "model", about: "The model itself.", required: true, patterns: ["*.onnx"] }] };

// ---------------------------------------------------------------------------------------------------------------------

console.log(`Filling ${server} with a demo…`);
const ada = await call("POST", "/accounts", adminKey, { name: "Ada", email: `ada-${crypto.randomUUID().slice(0, 8)}@example.test` });
const adaKey = await call("POST", `/accounts/${ada.id}/keys`, adminKey, { role: "account", name: "Ada's browser" });
const bram = await call("POST", "/accounts", adminKey, { name: "Bram", email: `bram-${crypto.randomUUID().slice(0, 8)}@example.test` });
const bramKey = await call("POST", `/accounts/${bram.id}/keys`, adminKey, { role: "account", name: "Bram's browser" });

const lab = await call("POST", "/pools", adaKey.secret, { name: "Home lab" });
const night = await call("POST", "/pools", adaKey.secret, { name: "Night batch" });
await call("POST", "/pools", bramKey.secret, { name: "Open studio", public: true });
await call("POST", `/pools/${lab.id}/members`, adaKey.secret, { accountId: bram.id });
await call("PUT", `/pools/${lab.id}/store`, adaKey.secret, await startBucket());

// A client key posts to `pool`; a worker key joins `pools`.
const key = (owner, role, name, pool, pools) => call("POST", `/accounts/${owner.account.id}/keys`, owner.secret, { role, name, pool, pools });
const adaOwner = { account: ada, secret: adaKey.secret };
const bramOwner = { account: bram, secret: bramKey.secret };
const photoApp = await key(adaOwner, "client", "photo-app", lab.id);
const notesSearch = await key(bramOwner, "client", "notes-search", lab.id);
// Ada's peons serve Night batch too, a tAIvern with no models yet, whose Models tab offers what they hold from the lab.
const desktopKey = await key(adaOwner, "worker", "desktop-gpu", undefined, [lab.id, night.id]);
const laptopKey = await key(adaOwner, "worker", "laptop", undefined, [lab.id, night.id]);
const rigKey = await key(bramOwner, "worker", "bram-rig", undefined, [lab.id]);
await key(adaOwner, "worker", "old-server");

// The lab's models, by the hashes of made-up files on a made-up hub: no weights are downloaded, the peons are fake.
const weights = (name, role, size) => ({ role, sha256: createHash("sha256").update(`${name} ${role}`).digest("hex"), size, url: `https://models.example/${name}/${role}.safetensors` });
const addModel = (name, version) => call("POST", `/pools/${lab.id}/models/${name}/versions`, photoApp.secret, version);
const vae = weights("shared", "vae", 335_000_000);
const imageV1 = await addModel("my-image-model", { plugin: "stable-diffusion-cpp", kinds: ["image.generate"], files: [weights("my-image-model-v1", "diffusion", 12_000_000_000), vae], requirements: { gpu: ["cuda", "vulkan"], vramGb: 8 }, licence: "my-licence", defaults: { steps: 30 } });
const imageV2 = await addModel("my-image-model", { plugin: "stable-diffusion-cpp", pluginVersion: "1.0", kinds: ["image.generate"], files: [weights("my-image-model-v2", "diffusion", 12_500_000_000), vae], requirements: { gpu: ["cuda", "vulkan"], vramGb: 8 }, licence: "my-licence", defaults: { steps: 28 }, source: "huggingface:my-org/my-image-model@0123456789abcdef0123456789abcdef01234567" });
const editModel = await addModel("my-edit-model", { plugin: "stable-diffusion-cpp", kinds: ["image.edit"], files: [weights("my-edit-model", "diffusion", 11_000_000_000), vae], licence: "my-licence" });
const embedding = await addModel("my-embedding-model", { plugin: "onnx", kinds: ["image.embed"], files: [weights("my-embedding-model", "model", 350_000_000)] });
await addModel("my-3d-model", { plugin: "image-to-3d", kinds: ["mesh.generate"], files: [weights("my-3d-model", "model", 4_000_000_000)] });
// A model of the lab's own, its file in the lab's store with no URL, which Night batch can't take from a peon.
const ownBytes = new TextEncoder().encode("my-own-model's weights");
const ownModel = await addModel("my-own-model", { plugin: "onnx", kinds: ["image.embed"], files: [{ role: "model", sha256: await upload(lab.id, photoApp.secret, ownBytes), size: ownBytes.length, url: null }] });
const filesOf = (...versions) => [...new Set(versions.flatMap((version) => version.files.map((file) => file.sha256)))];
const cache = (budgetGb, ...versions) => ({ usedBytes: versions.flatMap((version) => version.files).reduce((sum, file) => sum + file.size, 0), budgetBytes: budgetGb * 1_000_000_000 });

const desktopSays = { workerVersion: "0.1.0", plugins: [imagePlugin, { name: "test", version: "1.0.0", kinds: ["test.echo"] }], machine: { gpus: [gpu("a 12 GB GPU", 12, 3.4)], ramTotalGb: 32, ramFreeGb: 11.5 }, loadedFiles: [], filesOnDisk: filesOf(imageV2, editModel), cache: cache(100, imageV2, editModel) };
const laptopSays = { workerVersion: "0.1.0", plugins: [embedPlugin], machine: { gpus: [], ramTotalGb: 16, ramFreeGb: 7.2 }, loadedFiles: filesOf(embedding), filesOnDisk: filesOf(embedding, ownModel), cache: cache(20, embedding, ownModel) };
const desktop = new Peon("desktop-gpu", lab.id, desktopKey.secret, desktopSays, "work");
const laptop = new Peon("laptop", lab.id, laptopKey.secret, laptopSays, "idle");
// Their connections to Night batch, where they have nothing to do.
const nightDesktop = new Peon("desktop-gpu", night.id, desktopKey.secret, desktopSays, "busy");
const nightLaptop = new Peon("laptop", night.id, laptopKey.secret, laptopSays, "idle");
const rig = new Peon("bram-rig", lab.id, rigKey.secret, { workerVersion: "0.1.0", plugins: [imagePlugin], machine: { gpus: [gpu("a 16 GB GPU", 16, 9.1)], ramTotalGb: 64, ramFreeGb: 40 }, loadedFiles: filesOf(imageV2), filesOnDisk: filesOf(imageV1, imageV2), cache: cache(50, imageV1, imageV2) }, "busy");

const input = await upload(lab.id, photoApp.secret, photo());
const post = (giver, job) => call("POST", `/pools/${lab.id}/jobs`, giver.secret, job);
// A todo's input is a JSON document, which goes to the lab's store like any file: the board keeps its hash.
const todo = async (giver, value, files = []) => ({ input: await uploadDocument(lab.id, giver.secret, value), files });
const edit = async (prompt, extra = {}, strength = 0.6) => post(photoApp, { kind: "image.edit", model: "my-edit-model", todos: [await todo(photoApp, { prompt, strength }, [input])], requirements: { gpu: ["cuda", "vulkan"], vramGb: 8 }, tags: ["holiday album"], ...extra });
const generate = async (prompts, extra = {}) => post(photoApp, { kind: "image.generate", model: "my-image-model", todos: await Promise.all([prompts].flat().map((prompt) => todo(photoApp, { prompt, width: 256, height: 192 }))), tags: ["gallery"], ...extra });

console.log("Finished quests…");
await desktop.connect();
for (const prompt of ["turn it into a watercolour", "make it autumn", "add a lighthouse on the hill"]) {
    await edit(prompt);
    await desktop.take();
    await desktop.run(4, 400);
}
await edit("use the attached picture", {}, 2);
await desktop.take();
await desktop.fail("strength must be between 0 and 1, not 2.");
const cancelled = await generate("a castle at night");
await call("POST", `/pools/${lab.id}/jobs/${cancelled.id}/cancel`, photoApp.secret);

console.log("Peons online, and quests waiting…");
await rig.connect();
await rig.busy();
await laptop.connect();
await laptop.idle();
await nightDesktop.connect();
await nightDesktop.busy();
await nightLaptop.connect();
await nightLaptop.idle();
await edit("turn it into an oil painting", { priority: { class: "interactive", value: 0 } });
await desktop.take();
const working = desktop.run(40, 1500);
await generate("a harbour at dawn");
await generate(["a market in spring", "a market in summer", "a market in autumn", "a market in winter"], { priority: { class: "batch", value: 5 }, tags: ["gallery", "seasons"] });
await post(notesSearch, { kind: "mesh.generate", model: "my-3d-model", todos: [{ input: null, files: [input] }] });
await edit("print it as a poster", { requirements: { gpu: ["cuda"], vramGb: 24 } });
await generate("a lantern-lit street");

console.log(`
The demo is running. Open ${server}/ and sign in with an email and its password, an account key:

  Ada (owns "Home lab" and "Night batch")   ${ada.email}   ${adaKey.secret}
  Bram (a member of "Home lab")              ${bram.email}   ${bramKey.secret}

desktop-gpu works through the queue; photo-app posts a new quest now and then. Night batch has no models: its Models
tab offers Ada those her peons hold from Home lab. Ctrl+C to stop.`);

await working;
let posted = 0;
setInterval(() => void generate(`a scene for the gallery, number ${++posted}`).catch((error) => console.error(error.message)), 45_000);
for (;;) {
    await desktop.take();
    await desktop.run(20, 1500);
}
