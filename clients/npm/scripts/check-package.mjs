// Checks the package as npm would publish it: packs it, installs the tarball in a scratch project outside the
// repository, and there imports it as ESM, requires it as CommonJS, and type-checks code against its types, for both.
// The types must stand alone: the shared wire types are bundled into them, since @taiverns/shared isn't published.
//
//   npm run check:package -w @taiverns/client

import { execFileSync } from "node:child_process";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const client = dirname(dirname(fileURLToPath(import.meta.url)));
// The workspace's own TypeScript and Node types, wherever npm put them.
const resolve = createRequire(import.meta.url).resolve;
const tsc = join(dirname(resolve("typescript/package.json")), "bin", "tsc");
const typesOfNode = dirname(dirname(resolve("@types/node/package.json")));
// npm itself, as npm run names it, started with node: no shell on any system.
const npmCli = process.env.npm_execpath;
if (npmCli === undefined) throw new Error("Run it with npm: npm run check:package -w @taiverns/client.");
const npm = (args, cwd) => execFileSync(process.execPath, [npmCli, ...args], { cwd, encoding: "utf8", stdio: ["ignore", "pipe", "inherit"] });
const scratch = mkdtempSync(join(tmpdir(), "taiverns-client-package-"));
const node = (file) => execFileSync(process.execPath, [file], { cwd: scratch, encoding: "utf8", stdio: ["ignore", "pipe", "inherit"] });

try {
    // The build runs first (prepack), and says what it does on the same output: the JSON is what starts at a line of its own "[".
    const output = npm(["pack", "--json", "--pack-destination", scratch], client);
    const [packed] = JSON.parse(output.slice(output.search(/^\[$/m)));
    console.log(`Packed ${packed.filename}: ${packed.files.map((file) => file.path).join(", ")}`);
    writeFileSync(join(scratch, "package.json"), JSON.stringify({ name: "scratch", private: true }));
    npm(["install", "--no-audit", "--no-fund", "--ignore-scripts", join(scratch, packed.filename)], scratch);

    // What every form has to offer, and a hash it must get right.
    const use = (name) => `
        const expected = ["TaivernsClient", "PostedJob", "TaivernsError", "JobFailedError", "HuggingFace", "sha256Of", "hasEnded"];
        const missing = expected.filter((name) => typeof taiverns[name] !== "function");
        if (missing.length > 0) throw new Error("${name} lacks " + missing.join(", "));
        const client = new taiverns.TaivernsClient("http://taiverns.test", "my-pool", "my-key");
        if (client.pool !== "my-pool") throw new Error("${name}: the client lost its pool");
        const bytes = new TextEncoder().encode("a picture");
        taiverns.sha256Of(bytes).then((sha256) => {
            if (sha256 !== require("node:crypto").createHash("sha256").update(bytes).digest("hex")) throw new Error("${name}: a wrong sha256");
            console.log("${name}: works");
        });`;
    writeFileSync(join(scratch, "esm.mjs"), `import * as taiverns from "@taiverns/client";\nimport { createRequire } from "node:module";\nconst require = createRequire(import.meta.url);\n${use("ESM")}`);
    writeFileSync(join(scratch, "cjs.cjs"), `const taiverns = require("@taiverns/client");\n${use("CommonJS")}`);
    process.stdout.write(node("esm.mjs") + node("cjs.cjs"));

    // Code a project writes against the types, for import and for require; nodenext reads the package's exports as Node does.
    const typed = `
        const taiverns = new TaivernsClient("http://taiverns.test", "my-pool", "my-key");
        export async function edit(photo: string): Promise<number> {
            const job: PostedJob = await taiverns.post("image.edit", { prompt: "turn it into a watercolour" }, { files: [photo], model: "my-image-model", priority: { class: "interactive", value: 0 } });
            for await (const progress of job.progress()) console.log(progress.step);
            const result: TodoOutput<{ width: number }> = await job.result<{ width: number }>();
            const state: Job["state"] = job.job.state;
            const versions: ModelVersion[] = await taiverns.listModelVersions("my-image-model");
            return result.output.width + versions.length + state.length;
        }`;
    writeFileSync(join(scratch, "typed.mts"), `import { type Job, type ModelVersion, type PostedJob, TaivernsClient, type TodoOutput } from "@taiverns/client";\n${typed}`);
    writeFileSync(join(scratch, "typed.cts"), `import { type Job, type ModelVersion, type PostedJob, TaivernsClient, type TodoOutput } from "@taiverns/client";\n${typed}`);
    writeFileSync(join(scratch, "tsconfig.json"), JSON.stringify({ compilerOptions: { module: "nodenext", moduleResolution: "nodenext", target: "es2023", lib: ["es2024"], types: ["node"], typeRoots: [typesOfNode], strict: true, noEmit: true }, files: ["typed.mts", "typed.cts"] }));
    execFileSync(process.execPath, [tsc, "-p", scratch], { stdio: "inherit" });
    console.log("Types: they check, for import and require, with nothing but the package");
} finally {
    rmSync(scratch, { recursive: true, force: true });
}
