// A quest giver on @taiverns/client that follows its quest's progress, for the contract test that runs the .NET peon
// against it (NpmClientTests.cs): it posts a test.echo job with the input given, follows the job's events, and prints a
// line of JSON once it does, so that the test starts the peon only then; once the job ends, it prints another, with the
// job and every progress event it heard, in order. It connects with the connection string in TAIVERNS_URL.
//
//   TAIVERNS_URL=<connection string> node npm-progress-quest-giver.mjs <the client's built index.mjs> <the job's input, as JSON>

import { pathToFileURL } from "node:url";

const [client, input] = process.argv.slice(2);
const { TaivernsClient } = await import(pathToFileURL(client).href);
const taiverns = new TaivernsClient();
try {
    const posted = await taiverns.post("test.echo", JSON.parse(input));
    console.error(`Posted ${posted.id}.`);
    let job = posted.job;
    let following = false;
    const progress = [];
    for await (const event of taiverns.events(posted.id)) {
        if (!following) {
            following = true;
            process.stdout.write(`${JSON.stringify({ following: posted.id })}\n`);
        }
        if (event.type === "progress") progress.push(event.progress);
        else job = event.job;
    }
    console.error(`It ended: ${job.state}, with ${progress.length} progress events.`);
    process.stdout.write(`${JSON.stringify({ job, progress })}\n`);
} finally {
    taiverns.close();
}
