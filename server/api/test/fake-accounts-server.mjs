// The OneDrive, Google Drive and GitHub in memory of fake-accounts.ts over HTTP, each on a free port of 127.0.0.1, for the
// contract tests and for trying the dashboard: a server under `wrangler dev` started with the variables this prints signs
// its pools' owners in to them, and its users in with Microsoft, Google and GitHub, and its peons and quest givers follow
// the links they make. `node fake-accounts-server.mjs` prints those variables, as one line of JSON, once all listen; it
// runs until it is stopped. A sign-in needs no password: the fake signs the account in at once, and sends the browser
// back.

import { createServer } from "node:http";
import { Readable } from "node:stream";
import { FakeGitHub, FakeGoogleDrive, FakeOneDrive } from "./fake-accounts.ts";

/** What a browser needs to call it from the dashboard, as the providers allow their upload and download links. */
const cors = { "Access-Control-Allow-Origin": "*", "Access-Control-Allow-Methods": "GET, PUT, POST, DELETE", "Access-Control-Allow-Headers": "content-type, content-range", "Access-Control-Expose-Headers": "ETag, Location" };

/** Serves the fake made for the port it listens on. */
function serve(make) {
    let fake;
    const server = createServer(async (incoming, outgoing) => {
        try {
            const method = incoming.method ?? "GET";
            if (method === "OPTIONS") return outgoing.writeHead(204, cors).end();
            const headers = new Headers();
            for (const [name, value] of Object.entries(incoming.headers)) for (const each of [value ?? []].flat()) headers.append(name, each);
            const body = method === "GET" || method === "HEAD" ? undefined : Readable.toWeb(incoming);
            const response = await fake.fetch(new Request(new URL(incoming.url ?? "/", fake.origin), { method, headers, body, duplex: "half", redirect: "manual" }));
            outgoing.writeHead(response.status, { ...Object.fromEntries(response.headers), ...cors });
            outgoing.end(Buffer.from(await response.arrayBuffer()));
        } catch (error) {
            outgoing.writeHead(500, { "Content-Type": "text/plain" }).end(String(error));
        }
    });
    return new Promise((resolve) =>
        server.listen(0, "127.0.0.1", () => {
            fake = make(`http://127.0.0.1:${server.address().port}`);
            resolve(fake);
        })
    );
}

const [oneDrive, googleDrive, gitHub] = await Promise.all([serve((origin) => new FakeOneDrive(origin)), serve((origin) => new FakeGoogleDrive(origin)), serve((origin) => new FakeGitHub(origin))]);
process.stdout.write(`${JSON.stringify({ ...oneDrive.env(), ...googleDrive.env(), ...gitHub.env() })}\n`);
