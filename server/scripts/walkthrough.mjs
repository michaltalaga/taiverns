// A walk through one job, against a running server: a patron opens a pool, posts a job to it, connects a fake peon
// over the WebSocket, gets offered the job, sends a heartbeat, reports it done, and reads the result. It also uploads
// an input and an output file by hash to the pool, and follows the job as its quest giver.
//
//   npx wrangler dev                 (in server/, with ADMIN_KEY=… in server/.dev.vars)
//   npm run walkthrough -w server    (from the repository's root)
//
// TAIVERNS_URL (default http://localhost:8787) and ADMIN_KEY (default: the one in server/.dev.vars) say where and how.

import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";

const server = process.env.TAIVERNS_URL ?? "http://localhost:8787";
const adminKey = process.env.ADMIN_KEY ?? devVar("ADMIN_KEY");

function devVar(name) {
    const text = readFileSync(new URL("../.dev.vars", import.meta.url), "utf8");
    const line = text.split(/\r?\n/).find((candidate) => candidate.startsWith(`${name}=`));
    if (line === undefined) throw new Error(`Set ${name}, or put ${name}=… in server/.dev.vars.`);
    return line.slice(name.length + 1).trim();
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
    if (asked.upload !== null) {
        const response = await fetch(asked.upload.url, { method: asked.upload.method, headers: asked.upload.headers, body: bytes });
        if (!response.ok) throw new Error(`Upload: ${response.status} ${await response.text()}`);
    }
    console.log(`${sha256}: ${asked.exists ? "already there" : "uploaded"}`);
    return sha256;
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

step(`An admin makes a patron's account and its own key (${server})`);
const account = await call("POST", "/accounts", adminKey, { name: "walk-through patron" });
const own = await call("POST", `/accounts/${account.id}/keys`, adminKey, { role: "account", name: "walk-through patron's own key" });
console.log(`account ${account.id}, its own key ${own.id}`);

step("The patron opens a private pool, and makes a quest giver's key for it and a peon's key");
const opened = await call("POST", "/pools", own.secret, { name: "walk-through pool" });
const pool = `/pools/${opened.id}`;
const client = await call("POST", `/accounts/${account.id}/keys`, own.secret, { role: "client", name: "walk-through quest giver", pool: opened.id });
const worker = await call("POST", `/accounts/${account.id}/keys`, own.secret, { role: "worker", name: "walk-through peon" });
console.log(`pool ${opened.id} (public: ${opened.public}), client key ${client.id}, worker key ${worker.id}`);

step("The quest giver uploads an input file by hash");
const input = await uploadFile(pool, client.secret, new TextEncoder().encode("an input picture, in bytes"));

step("The quest giver posts a job");
const posted = await call("POST", `${pool}/jobs`, client.secret, { kind: "test.echo", input: { text: "turn it into a watercolour" }, files: [input], model: "my-image-model", priority: { class: "interactive", value: 0 } });
console.log(`job ${posted.id}: ${posted.state}`);

step("The quest giver follows the job");
const events = openSocket(`${pool}/jobs/${posted.id}/events`, client.secret);
await events.opened;
await expectMessage(events, "state");

step("A fake peon connects over the WebSocket and registers");
const peon = openSocket(`${pool}/workers/connect`, worker.secret);
await peon.opened;
peon.send({ type: "register", workerVersion: "0.0.0", plugins: [{ name: "test", kinds: ["test.echo"] }], machine: { gpus: [{ name: "a GPU", backends: ["cuda"], vramTotalGb: 8, vramFreeGb: 7 }], ramTotalGb: 32, ramFreeGb: 24 }, loadedModel: null, modelsOnDisk: ["my-image-model"] });
await expectMessage(peon, "registered");

step("The peon says it is ready, and is offered the job with a lease");
peon.send({ type: "ready" });
const { job: offer } = await expectMessage(peon, "offer");
await expectMessage(events, "state");

step("The peon sends a heartbeat with progress");
peon.send({ type: "heartbeat", job: { id: offer.id, attempt: offer.attempt, progress: { stage: "run", step: 1, steps: 2, message: "halfway", preview: null } }, loadedModel: "my-image-model", freeMemory: { ramGb: 20, vramGb: [1.5] } });
await expectMessage(peon, "heartbeatAck");
await expectMessage(events, "state");
await expectMessage(events, "progress");

step("The peon uploads its output and reports the job done");
const output = await uploadFile(pool, worker.secret, new TextEncoder().encode("the output picture, in bytes"));
const report = { attempt: offer.attempt, result: { output: { text: offer.input.text, done: true }, files: [output] }, record: { plugin: "test", workerVersion: "0.0.0", model: { id: "my-image-model", files: [] }, seed: 42, parameters: { steps: 2 }, timings: { run: 1200 } } };
await call("POST", `${pool}/jobs/${offer.id}/done`, worker.secret, report);
await call("POST", `${pool}/jobs/${offer.id}/done`, worker.secret, report);
console.log("done, reported twice: both accepted");
await expectMessage(events, "end");

step("The quest giver reads the result, and downloads the output file");
const result = await call("GET", `${pool}/jobs/${posted.id}`, client.secret);
console.log(JSON.stringify({ state: result.state, result: result.result, attempts: result.attempts }, null, 2));
const downloaded = await fetch(`${server}${pool}/files/${result.result.files[0]}`, { headers: { Authorization: `Bearer ${client.secret}` } });
console.log(`output file: ${JSON.stringify(await downloaded.text())}`);

step("Another patron's key can't see the pool's job");
const stranger = await call("POST", "/accounts", adminKey, { name: "walk-through stranger" });
const strangerOwn = await call("POST", `/accounts/${stranger.id}/keys`, adminKey, { role: "account", name: "the stranger's own key" });
const hidden = await fetch(`${server}${pool}/jobs/${posted.id}`, { headers: { Authorization: `Bearer ${strangerOwn.secret}` } });
console.log(`GET ${pool}/jobs/${posted.id} with the stranger's key: ${hidden.status}`);
if (hidden.status !== 404) throw new Error("The stranger saw the job.");

peon.socket.close(1000, "The walk-through is done.");
if (result.state !== "succeeded") throw new Error(`The job ended ${result.state}.`);
step("The walk-through worked");
