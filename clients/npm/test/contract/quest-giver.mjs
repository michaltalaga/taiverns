// A quest giver in a process of its own, for the contract test that checks the process ends by itself (process.test.ts):
// it posts two test.echo jobs, one with an input file and one with none, waits for both to end, reads the loot, closes
// the client, and prints the jobs' states and the loot's bytes as one line of JSON. It never calls process.exit: whatever
// the client leaves open keeps it running. It connects as a project does, with the connection string in TAIVERNS_URL.
//
//   TAIVERNS_URL=<connection string> node quest-giver.mjs <the client's built index.mjs> <input file> <loot folder>

import { pathToFileURL } from "node:url";

const [client, input, loot] = process.argv.slice(2);
const { TaivernsClient } = await import(pathToFileURL(client).href);
const taiverns = new TaivernsClient(undefined, { lootFolder: loot });
try {
    const jobs = await Promise.all([taiverns.post("test.echo", { text: "with a file" }, { files: [input] }), taiverns.post("test.echo", { text: "with no file" })]);
    const results = await Promise.all(jobs.map((job) => job.result()));
    const bytes = await taiverns.readFile(results[0].files[0]);
    process.stdout.write(`${JSON.stringify({ states: jobs.map((job) => job.job.state), loot: Buffer.from(bytes).toString("base64") })}\n`);
} finally {
    taiverns.close();
}
