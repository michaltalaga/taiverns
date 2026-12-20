// Pins a Python plugin's packages for one system, as its engine downloads them (DESIGN.md, "Getting the engine"): resolves
// a requirements file with uv for that system and Python, without building anything from source, then writes each
// package's one wheel by its URL, sha256 and size. Where an index gives no size, it is asked for with a HEAD request; where
// it gives no sha256, as a page of links doesn't, the wheel is downloaded and hashed.
// Run: node scripts/python-packages.ts <requirements.txt> <python version> <uv's --python-platform> <out.json>
// Needs uv. Behind a proxy, set NODE_USE_ENV_PROXY=1.
import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

interface Wheel {
    name: string;
    version: string;
    url: string;
    sha256: string | null;
    size: number | null;
}

const PACKAGE_HEADER = /^\[\[packages\]\]$/m;
const SHA256 = /^[0-9a-f]{64}$/;

function fail(message: string): never {
    console.error(message);
    process.exit(1);
}

function field(block: string, name: string): string {
    return block.match(new RegExp(`^${name} = "([^"]+)"$`, "m"))?.[1] ?? fail(`A package without ${name}: ${block}`);
}

/** The first wheel uv lists for a package, its most specific for the system; or the archive it names by URL. */
function wheelOf(block: string): Wheel {
    // A list of several wheels takes a line for each, after its first line.
    const start = block.search(/^(?:wheels|archive) = /m);
    if (start < 0) fail(`A package with no wheel: ${block}`);
    const first = block.slice(start).split("{ url = ")[1] ?? fail(`A package with no URL: ${block}`);
    const url = first.match(/^"([^"]+)"/)?.[1] ?? fail(`A package with no URL: ${block}`);
    return {
        name: field(block, "name"),
        version: field(block, "version"),
        url,
        sha256: first.match(/sha256 = "([0-9a-f]{64})"/)?.[1] ?? null,
        size: Number(first.match(/size = (\d+)/)?.[1] ?? Number.NaN) || null,
    };
}

function resolve(requirements: string, python: string, platform: string): Wheel[] {
    const folder = mkdtempSync(join(tmpdir(), "python-packages-"));
    const lock = join(folder, "pylock.toml");
    try {
        execFileSync("uv", ["pip", "compile", requirements, "--python-version", python, "--python-platform", platform, "--no-build", "--format", "pylock.toml", "-o", lock, "--quiet"], { stdio: "inherit" });
        return readFileSync(lock, "utf8").split(PACKAGE_HEADER).slice(1).map(wheelOf);
    } finally {
        rmSync(folder, { recursive: true, force: true });
    }
}

async function sizeOf(url: string): Promise<number> {
    const answer = await fetch(url, { method: "HEAD", redirect: "follow" });
    const length = Number(answer.headers.get("content-length"));
    if (!answer.ok || !length) fail(`${url} answered ${answer.status} with no size.`);
    return length;
}

async function hashOf(url: string): Promise<{ sha256: string; size: number }> {
    const answer = await fetch(url, { redirect: "follow" });
    if (!answer.ok || !answer.body) fail(`${url} answered ${answer.status}.`);
    const hash = createHash("sha256");
    let size = 0;
    for await (const chunk of answer.body) {
        hash.update(chunk);
        size += chunk.length;
    }
    return { sha256: hash.digest("hex"), size };
}

async function complete(wheel: Wheel): Promise<Wheel> {
    if (wheel.sha256 === null) return { ...wheel, ...await hashOf(wheel.url) };
    if (wheel.size === null) return { ...wheel, size: await sizeOf(wheel.url) };
    return wheel;
}

const [requirements, python, platform, out] = process.argv.slice(2);
if (!requirements || !python || !platform || !out) fail("Usage: node scripts/python-packages.ts <requirements.txt> <python version> <uv's --python-platform> <out.json>");
const wheels: Wheel[] = [];
for (const wheel of resolve(requirements, python, platform)) wheels.push(await complete(wheel));
for (const wheel of wheels) if (!wheel.sha256 || !SHA256.test(wheel.sha256) || !wheel.size) fail(`${wheel.name} has no sha256 or size.`);
wheels.sort((a, b) => a.name.localeCompare(b.name));
writeFileSync(out, `${JSON.stringify(wheels, null, 2)}\n`);
console.log(`${wheels.length} wheels, ${(wheels.reduce((sum, wheel) => sum + (wheel.size ?? 0), 0) / 1e9).toFixed(2)} GB, in ${out}`);
