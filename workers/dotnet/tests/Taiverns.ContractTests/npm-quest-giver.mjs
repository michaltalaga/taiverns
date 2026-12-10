// A quest giver on @taiverns/client, for the contract test that runs the .NET peon against it (NpmClientTests.cs): it posts
// a test.echo job with one input file, waits for the job's end, reads its loot, and prints the job and the loot's bytes as
// one line of JSON; what it does goes to stderr as it does it. It ends once nothing is left open: the client closed, and
// its quest's connections with it. It connects as a project does, with the connection string in TAIVERNS_URL, which
// the test makes with Taiverns.Client's own code, so that the npm client reads what the .NET one makes.
//
//   TAIVERNS_URL=<connection string> node npm-quest-giver.mjs <the client's built index.mjs> <input file> <loot folder>

import { pathToFileURL } from "node:url";

const [client, input, loot] = process.argv.slice(2);
const { TaivernsClient } = await import(pathToFileURL(client).href);
const taiverns = new TaivernsClient(undefined, { lootFolder: loot });
try {
    const job = await taiverns.post("test.echo", { text: "from a quest giver on npm" }, { files: [input] });
    console.error(`Posted ${job.id}.`);
    const result = await job.result();
    console.error(`It ended: ${job.job.state}, with loot ${result.files.join(", ")}.`);
    const bytes = await taiverns.readFile(result.files[0]);
    process.stdout.write(`${JSON.stringify({ job: job.job, loot: Buffer.from(bytes).toString("base64") })}\n`);
} finally {
    taiverns.close();
}
