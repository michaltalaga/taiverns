// A quest giver on @taiverns/client, for the contract test that runs the .NET peon against it (NpmClientTests.cs): it posts
// a test.echo job with one input file, waits for the job's end, reads its loot, and prints the job and the loot's bytes as
// one line of JSON; what it does goes to stderr as it does it.
//
//   node npm-quest-giver.mjs <the client's built index.mjs> <server> <pool> <client key> <input file> <loot folder>
//
// It exits once it has said so, rather than when nothing is left open: the server closes a job's WebSockets when the job
// ends, and Node's WebSocket then waits for the connection under it to close, which wrangler dev leaves open.

import { pathToFileURL } from "node:url";

const [client, server, pool, key, input, loot] = process.argv.slice(2);
const { TaivernsClient } = await import(pathToFileURL(client).href);
const taiverns = new TaivernsClient(server, pool, key, { lootFolder: loot });
try {
    const job = await taiverns.post("test.echo", { text: "from a quest giver on npm" }, { files: [input] });
    console.error(`Posted ${job.id}.`);
    const result = await job.result();
    console.error(`It ended: ${job.job.state}, with loot ${result.files.join(", ")}.`);
    const bytes = await taiverns.readFile(result.files[0]);
    process.stdout.write(`${JSON.stringify({ job: job.job, loot: Buffer.from(bytes).toString("base64") })}\n`, () => process.exit(0));
} catch (error) {
    console.error(error);
    process.exit(1);
} finally {
    taiverns.close();
}
