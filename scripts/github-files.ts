// Pins a program's source files at one commit, as a plugin's engine downloads them (DESIGN.md, "Getting the engine"): each
// file from GitHub's raw files at the commit, by its path, sha256 and size. A file's raw bytes at a commit never change,
// where an archive GitHub makes of the commit may. Reads a clone checked out at the commit, so it needs no network.
// Run: node scripts/github-files.ts <clone> <owner/repo> <out.json> <path or folder>...
import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import { writeFileSync } from "node:fs";

function git(clone: string, args: string[]): Buffer {
    return execFileSync("git", ["-C", clone, ...args], { maxBuffer: 1 << 30 });
}

const [clone, repository, out, ...paths] = process.argv.slice(2);
if (!clone || !repository || !out || paths.length === 0) {
    console.error("Usage: node scripts/github-files.ts <clone> <owner/repo> <out.json> <path or folder>...");
    process.exit(1);
}
const commit = git(clone, ["rev-parse", "HEAD"]).toString().trim();
const files = git(clone, ["ls-files", "-z", "--", ...paths]).toString().split("\0").filter(path => path.length > 0).sort();
const pinned = files.map(path => {
    // The file as the commit holds it, whatever the working tree's line endings.
    const bytes = git(clone, ["show", `${commit}:${path}`]);
    return { path, url: `https://raw.githubusercontent.com/${repository}/${commit}/${path}`, sha256: createHash("sha256").update(bytes).digest("hex"), size: bytes.length };
});
writeFileSync(out, `${JSON.stringify({ commit, files: pinned }, null, 2)}\n`);
console.log(`${pinned.length} files of ${repository} at ${commit}, in ${out}`);
