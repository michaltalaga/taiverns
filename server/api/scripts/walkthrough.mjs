// A walk through one job, against a running server: a user opens a pool, posts a job to it, connects a fake peon
// over the WebSocket, gets offered the job, sends a heartbeat, reports it done, and reads the result. It also connects
// a bucket as the pool's store, uploads the input and output, files and JSON documents, by hash to it, and follows the job
// as its quest giver.
//
//   npx wrangler dev                          (in server/api/)
//   npm run walkthrough -w @taiverns/server   (from the repository's root)
//
// TAIVERNS_TEST_SERVER (default http://localhost:8787) and ADMIN_KEY, an admin's account key (by default it sets a fresh server
// up), say where and how.
// The bucket is S3's API in memory (server/api/test/fake-s3-server.mjs), which the script starts on 127.0.0.1 and stops
// when it ends: the server must reach it there, as one under `wrangler dev` on the same machine does.

import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import { fileURLToPath } from "node:url";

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

function step(text) {
    console.log(`\n== ${text}`);
}

async function call(method, path, key, body) {
    const response = await fetch(server + path, { method, headers: { Authorization: `Bearer ${key}`, ...(body === undefined ? {} : { "Content-Type": "application/json" }) }, body: body === undefined ? undefined : JSON.stringify(body) });
    const text = await response.text();
    if (!response.ok) throw new Error(`${method} ${path}: ${response.status} ${text}`);
    return text === "" ? null : JSON.parse(text);
}

async function uploadFile(pool, key, bytes) {
    const sha256 = createHash("sha256").update(bytes).digest("hex");
    const asked = await call("POST", `${pool}/files`, key, { sha256, size: bytes.length });
    for (const part of asked.upload?.parts ?? []) {
        const response = await fetch(part.url, { method: part.method, headers: part.headers, body: bytes.subarray(part.offset, part.offset + part.length) });
        if (!response.ok) throw new Error(`Upload: ${response.status} ${await response.text()}`);
    }
    // The plan's end: the pool holds the file once the store has its bytes. The files here go in one part, whose end takes no body.
    if (asked.upload !== null) {
        const { method, url, headers } = asked.upload.complete;
        const response = await fetch(url, { method, headers });
        if (!response.ok) throw new Error(`Upload's end: ${response.status} ${await response.text()}`);
    }
    console.log(`${sha256}: ${asked.exists ? "already there" : "uploaded"}`);
    return sha256;
}

/** Uploads a JSON document, a todo's input or output, and returns it as the board names it: by sha256 and size. */
async function uploadDocument(pool, key, value) {
    const bytes = new TextEncoder().encode(JSON.stringify(value));
    return { sha256: await uploadFile(pool, key, bytes), size: bytes.length };
}

/** Starts the bucket in memory, and gives its credentials, as `PUT /pools/{pool}/store` takes them, once it listens. */
async function startBucket() {
    const bucket = spawn(process.execPath, [fileURLToPath(new URL("../test/fake-s3-server.mjs", import.meta.url))], { stdio: ["ignore", "pipe", "inherit"] });
    // Stopped however the script ends, a failure included.
    process.on("exit", () => bucket.kill());
    const credentials = await new Promise((resolve, reject) => {
        let said = "";
        bucket.stdout.on("data", (chunk) => {
            said += chunk.toString();
            if (said.includes("\n")) resolve(JSON.parse(said.split("\n")[0]));
        });
        bucket.once("exit", () => reject(new Error("The bucket in memory didn't start.")));
    });
    return { credentials, stop: () => bucket.kill() };
}

/** A WebSocket whose messages are taken in order. Node's WebSocket takes headers, which carry the key. */
function openSocket(path, key) {
    const socket = new WebSocket(server.replace(/^http/, "ws") + path, { headers: { Authorization: `Bearer ${key}` } });
    const received = [];
    const waiting = [];
    socket.addEventListener("message", (event) => {
        const message = JSON.parse(event.data);
        const waiter = waiting.shift();
        if (waiter === undefined) received.push(message);
        else waiter(message);
    });
    const next = () => (received.length > 0 ? Promise.resolve(received.shift()) : new Promise((resolve) => waiting.push(resolve)));
    const opened = new Promise((resolve, reject) => {
        socket.addEventListener("open", () => resolve(), { once: true });
        socket.addEventListener("error", () => reject(new Error(`Couldn't open ${path}.`)), { once: true });
    });
    return { socket, next, opened, send: (message) => socket.send(JSON.stringify(message)) };
}

async function expectMessage(connection, type) {
    const message = await connection.next();
    if (message.type !== type) throw new Error(`Expected ${type}, got ${JSON.stringify(message)}`);
    console.log("<-", JSON.stringify(message));
    return message;
}

step(`An admin makes a user's account and its own key (${server})`);
const account = await call("POST", "/accounts", adminKey, { name: "walk-through user", email: `walk-through-${crypto.randomUUID().slice(0, 8)}@example.test` });
const own = await call("POST", `/accounts/${account.id}/keys`, adminKey, { role: "account", name: "walk-through user's own key" });
console.log(`account ${account.id}, its own key ${own.id}`);

step("The user opens a private pool, and makes a quest giver's key for it and a peon's key");
const opened = await call("POST", "/pools", own.secret, { name: "walk-through pool" });
const pool = `/pools/${opened.id}`;
const client = await call("POST", `/accounts/${account.id}/keys`, own.secret, { role: "client", name: "walk-through quest giver", pool: opened.id });
const worker = await call("POST", `/accounts/${account.id}/keys`, own.secret, { role: "worker", name: "walk-through peon" });
console.log(`pool ${opened.id} (public: ${opened.public}), client key ${client.id}, worker key ${worker.id}`);

step("The user connects a bucket as the pool's store, to hold its files");
const bucket = await startBucket();
const store = await call("PUT", `${pool}/store`, own.secret, bucket.credentials);
console.log(`bucket ${store.bucket} at ${store.endpoint}`);

step("The quest giver uploads an input file, and its todo's input as a JSON document, by hash");
const input = await uploadFile(pool, client.secret, new TextEncoder().encode("an input picture, in bytes"));
const inputDocument = await uploadDocument(pool, client.secret, { text: "turn it into a watercolour" });

step("The quest giver adds a model to the pool, by its files' hashes, and the name points at its first version");
const weights = createHash("sha256").update("the weights of a model on a hub").digest("hex");
const model = await call("POST", `${pool}/models/my-image-model/versions`, client.secret, { plugin: "test", kinds: ["test.echo"], files: [{ role: "weights", sha256: weights, size: 31, url: "https://models.example/my-image-model/weights.bin" }] });
console.log(`model ${model.name}, version ${model.version}`);

step("The quest giver posts a job of one todo, whose input and files the board knows by hash");
const posted = await call("POST", `${pool}/jobs`, client.secret, { kind: "test.echo", todos: [{ input: inputDocument, files: [input] }], model: "my-image-model", priority: { class: "interactive", value: 0 } });
console.log(`job ${posted.id}: ${posted.state}`);

step("The quest giver connects to the pool, once for all its jobs, and follows this one");
const events = openSocket(`${pool}/events`, client.secret);
await events.opened;
events.send({ type: "follow", jobs: [posted.id] });
await expectMessage(events, "state");

step("A fake peon connects over the WebSocket and registers");
const peon = openSocket(`${pool}/workers/connect`, worker.secret);
await peon.opened;
peon.send({ type: "register", protocol: 2, workerVersion: "0.0.0", plugins: [{ name: "test", version: "1.0.0", kinds: ["test.echo"] }], machine: { gpus: [{ name: "a GPU", backends: ["cuda"], vramTotalGb: 8, vramFreeGb: 7 }], ramTotalGb: 32, ramFreeGb: 24 }, loadedFiles: [], filesOnDisk: [weights], cache: { usedBytes: 31, budgetBytes: 1_000_000 } });
await expectMessage(peon, "registered");

step("The peon says it is ready, and is offered the job with a lease");
peon.send({ type: "ready" });
const { job: offer } = await expectMessage(peon, "offer");
await expectMessage(events, "state");

step("The peon sends a heartbeat with progress");
peon.send({ type: "heartbeat", job: { id: offer.id, attempt: offer.attempt, progress: { stage: "run", step: 1, steps: 2, message: "halfway", preview: null, todo: 1, todos: 1 } }, loadedFiles: [weights], freeMemory: { ramGb: 20, vramGb: [1.5] } });
await expectMessage(peon, "heartbeatAck");
await expectMessage(events, "state");
await expectMessage(events, "progress");

step("The peon reads its todo's input from the store, uploads its output, and reports the job done");
const todoInput = await (await fetch(`${server}${pool}/files/${offer.todos[0].input.sha256}`, { headers: { Authorization: `Bearer ${worker.secret}` } })).json();
const output = await uploadFile(pool, worker.secret, new TextEncoder().encode("the output picture, in bytes"));
const outputDocument = await uploadDocument(pool, worker.secret, { output: { text: todoInput.text, done: true }, seed: 42, parameters: { steps: 2 } });
const report = { attempt: offer.attempt, result: { todos: [{ output: outputDocument, files: [output], error: null }] }, record: { plugin: "test", pluginVersion: "1.0.0", workerVersion: "0.0.0", model: { id: `${offer.model.name}@${offer.model.version}`, files: offer.model.files.map((file) => file.sha256) }, timings: { run: 1200 } } };
await call("POST", `${pool}/jobs/${offer.id}/done`, worker.secret, report);
await call("POST", `${pool}/jobs/${offer.id}/done`, worker.secret, report);
console.log("done, reported twice: both accepted");
await expectMessage(events, "end");
// It follows no other job: it closes its connection.
events.socket.close(1000, "The quest giver follows nothing more.");

step("The quest giver reads the result, and downloads its todo's output and output file");
const result = await call("GET", `${pool}/jobs/${posted.id}`, client.secret);
console.log(JSON.stringify({ state: result.state, result: result.result, attempts: result.attempts }, null, 2));
const [todo] = result.result.todos;
const read = async (sha256) => (await fetch(`${server}${pool}/files/${sha256}`, { headers: { Authorization: `Bearer ${client.secret}` } })).text();
console.log(`output: ${await read(todo.output.sha256)}`);
console.log(`output file: ${JSON.stringify(await read(todo.files[0]))}`);

step("Another user's key can't see the pool's job");
const stranger = await call("POST", "/accounts", adminKey, { name: "walk-through stranger", email: `stranger-${crypto.randomUUID().slice(0, 8)}@example.test` });
const strangerOwn = await call("POST", `/accounts/${stranger.id}/keys`, adminKey, { role: "account", name: "the stranger's own key" });
const hidden = await fetch(`${server}${pool}/jobs/${posted.id}`, { headers: { Authorization: `Bearer ${strangerOwn.secret}` } });
console.log(`GET ${pool}/jobs/${posted.id} with the stranger's key: ${hidden.status}`);
if (hidden.status !== 404) throw new Error("The stranger saw the job.");

peon.socket.close(1000, "The walk-through is done.");
bucket.stop();
if (result.state !== "succeeded") throw new Error(`The job ended ${result.state}.`);
step("The walk-through worked");
