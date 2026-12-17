// Pulls in the changes of every Copier template this project is made from: project-template first, then each template
// layered on top of it. A template is found by its answers file in the repository's root: .copier-answers.yml for
// project-template, .copier-answers.<name>.yml for a layer (its copier.yml's _answers_file), so a new layer needs no
// change here. Copier updates only a clean working tree, so each template's changes get a commit of their own before the
// next template runs. An update that leaves a conflict stops it: resolve the conflict, commit, and run it again; a
// template already up to date changes nothing. Needs git and uv (uvx).
// Run from anywhere in the project: node scripts/update-templates.ts
import { execFileSync } from "node:child_process";
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const BASE_ANSWERS_FILE = ".copier-answers.yml";
const ANSWERS_FILE_PATTERN = /^\.copier-answers(\.[^.]+)?\.yml$/;
const CONFLICT_MARKER = /^<<<<<<< /m;
const REJECTED_CHANGES_SUFFIX = ".rej";
// The length of "XY " before each path in `git status --porcelain`.
const STATUS_PREFIX_LENGTH = 3;

const root = join(dirname(fileURLToPath(import.meta.url)), "..");

function fail(message: string): never {
    console.error(`\n${message}`);
    process.exit(1);
}

function git(...args: string[]): string {
    return execFileSync("git", args, { cwd: root, encoding: "utf8" });
}

function changedFiles(): string[] {
    return git("status", "--porcelain", "-z", "--untracked-files=all")
        .split("\0")
        .filter((entry) => entry.length > STATUS_PREFIX_LENGTH)
        .map((entry) => entry.slice(STATUS_PREFIX_LENGTH));
}

function hasConflict(file: string): boolean {
    if (file.endsWith(REJECTED_CHANGES_SUFFIX)) return true;
    const path = join(root, file);
    return existsSync(path) && CONFLICT_MARKER.test(readFileSync(path, "utf8"));
}

// project-template first, since the layers build on what it renders.
function answersFiles(): string[] {
    const layers = readdirSync(root)
        .filter((name) => ANSWERS_FILE_PATTERN.test(name) && name !== BASE_ANSWERS_FILE)
        .sort();
    return existsSync(join(root, BASE_ANSWERS_FILE)) ? [BASE_ANSWERS_FILE, ...layers] : layers;
}

function answer(answersFile: string, key: string): string {
    const line = readFileSync(join(root, answersFile), "utf8").match(new RegExp(`^${key}: *(.+)$`, "m"));
    return line?.[1]?.trim() ?? "?";
}

function runCopierUpdate(answersFile: string): void {
    try {
        execFileSync("uvx", ["copier", "update", "--defaults", "--conflict", "inline", "--answers-file", answersFile], { cwd: root, stdio: "inherit" });
    } catch (error) {
        const missing = (error as NodeJS.ErrnoException).code === "ENOENT";
        fail(missing ? "uvx isn't installed: install uv (https://docs.astral.sh/uv/) and run this again." : `Copier failed to update ${answersFile}; see above.`);
    }
}

function commitUpdate(answersFile: string): void {
    const message = `Pull in ${answer(answersFile, "_src_path")}'s changes, up to ${answer(answersFile, "_commit")}`;
    git("add", "--all");
    execFileSync("git", ["commit", "--quiet", "--message", message], { cwd: root, stdio: "inherit" });
    console.log(`Committed: ${message}`);
}

function updateTemplate(answersFile: string): void {
    console.log(`\n== ${answersFile}`);
    runCopierUpdate(answersFile);
    const changed = changedFiles();
    if (changed.length === 0) {
        console.log("Already up to date.");
        return;
    }
    const conflicts = changed.filter(hasConflict);
    if (conflicts.length > 0) {
        fail(`Conflicts to resolve in:\n  ${conflicts.join("\n  ")}\nResolve them, commit, and run this again.`);
    }
    commitUpdate(answersFile);
}

if (changedFiles().length > 0) fail("Commit or stash your changes first: Copier updates only a clean working tree.");
const files = answersFiles();
if (files.length === 0) fail(`No ${BASE_ANSWERS_FILE} here: this project wasn't made from a Copier template.`);
for (const file of files) updateTemplate(file);
console.log("\nEvery template is up to date. Look over the new commits, run the full check, and push.");
