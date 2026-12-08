// The fake bucket of fake-s3.ts over HTTP, for the contract tests: a server under `wrangler dev` connects it as a pool's
// store. `node fake-s3-server.mjs` listens on a free port of 127.0.0.1 and prints the store's credentials, as one line of
// JSON, once it does; it runs until it is stopped.

import { createServer } from "node:http";
import { Readable } from "node:stream";
import { FakeS3 } from "./fake-s3.ts";

let fake;
const server = createServer(async (incoming, outgoing) => {
    try {
        const method = incoming.method ?? "GET";
        const headers = new Headers();
        for (const [name, value] of Object.entries(incoming.headers)) for (const each of [value ?? []].flat()) headers.append(name, each);
        const body = method === "GET" || method === "HEAD" ? undefined : Readable.toWeb(incoming);
        const response = await fake.fetch(new Request(new URL(incoming.url ?? "/", fake.credentials.endpoint), { method, headers, body, duplex: "half" }));
        outgoing.writeHead(response.status, Object.fromEntries(response.headers));
        outgoing.end(Buffer.from(await response.arrayBuffer()));
    } catch (error) {
        outgoing.writeHead(500, { "Content-Type": "text/plain" }).end(String(error));
    }
});
server.listen(0, "127.0.0.1", () => {
    fake = new FakeS3({ endpoint: `http://127.0.0.1:${server.address().port}`, bucket: "my-bucket", accessKeyId: "my-access-key-id", secretAccessKey: "my-secret-access-key", region: "auto" });
    process.stdout.write(`${JSON.stringify(fake.credentials)}\n`);
});
