// Run with: node --test ".claude/hooks/*.test.ts" (needs npm ci first)
import { spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { after, test } from "node:test";
import assert from "node:assert/strict";

const HOOK = join(import.meta.dirname, "formatEditedFile.ts");
const ROOT = resolve(import.meta.dirname, "..", "..");
const SCRATCH_IN_REPOSITORY = mkdtempSync(join(ROOT, "hook-test-"));
const SCRATCH_OUTSIDE = mkdtempSync(join(tmpdir(), "hook-test-"));

after(() => {
    rmSync(SCRATCH_IN_REPOSITORY, { recursive: true, force: true });
    rmSync(SCRATCH_OUTSIDE, { recursive: true, force: true });
});

/** Runs the hook on one edited file; returns what it tells Claude, if anything. */
function runHook(toolName: string, filePath: string): string | undefined {
    const result = spawnSync(process.execPath, [HOOK], {
        input: JSON.stringify({ hook_event_name: "PostToolUse", tool_name: toolName, tool_input: { file_path: filePath } }),
        encoding: "utf8",
    });
    assert.equal(result.status, 0, result.stderr);
    return result.stdout ? JSON.parse(result.stdout).hookSpecificOutput.additionalContext : undefined;
}

/** What dprint itself, with the repository's settings, makes of a file of this name and content. */
function formatted(name: string, content: string): string {
    const result = spawnSync(process.execPath, [join(ROOT, "node_modules", "dprint", "bin.cjs"), "fmt", "--stdin", name], { cwd: ROOT, input: content, encoding: "utf8" });
    assert.equal(result.status, 0, result.stderr);
    return result.stdout;
}

function scratchFile(dir: string, name: string, content: string): string {
    const filePath = join(dir, name);
    mkdirSync(dirname(filePath), { recursive: true });
    writeFileSync(filePath, content);
    return filePath;
}

const messy = "export const a = {b:1,   c:2}\n";

test("formats a TypeScript file edited in the repository", () => {
    const file = scratchFile(SCRATCH_IN_REPOSITORY, "messy.ts", messy);
    assert.equal(runHook("Edit", file), undefined);
    assert.notEqual(readFileSync(file, "utf8"), messy);
    assert.equal(readFileSync(file, "utf8"), formatted("messy.ts", messy));
});

test("formats a JavaScript module written in the repository", () => {
    const file = scratchFile(SCRATCH_IN_REPOSITORY, "messy.mjs", messy.replace("const", "let"));
    runHook("Write", file);
    assert.equal(readFileSync(file, "utf8"), formatted("messy.mjs", messy.replace("const", "let")));
});

test("keeps long lines whole and line breaks where they were written", () => {
    const items = Array.from({ length: 30 }, (_, index) => `"item ${index}"`).join(", ");
    const source = `export const long = [${items}];\nexport const kept = [\n    "first",\n    "second",\n];\n`;
    const file = scratchFile(SCRATCH_IN_REPOSITORY, "lines.ts", source);
    runHook("Edit", file);
    assert.equal(readFileSync(file, "utf8"), source);
});

test("keeps the line endings the file has", () => {
    const withCrlf = messy.replaceAll("\n", "\r\n") + "export const d = 3;\r\n";
    const file = scratchFile(SCRATCH_IN_REPOSITORY, "crlf.ts", withCrlf);
    runHook("Edit", file);
    const result = readFileSync(file, "utf8");
    assert.equal(result, formatted("crlf.ts", withCrlf));
    assert.equal(result.split("\r\n").length, result.split("\n").length);
});

test("tells Claude about lint errors the fixes can't remove", () => {
    const file = scratchFile(SCRATCH_IN_REPOSITORY, "buggy.ts", "export const isMissing = (x: number) => x == NaN;\n");
    assert.match(runHook("Write", file) ?? "", /use-isnan/);
});

test("reports type-aware lint errors, such as a promise nobody waits for", () => {
    const source = "async function load() {\n    return 1;\n}\nexport function start() {\n    load();\n}\n";
    const file = scratchFile(SCRATCH_IN_REPOSITORY, "floating.ts", source);
    assert.match(runHook("Edit", file) ?? "", /no-floating-promises/);
});

test("leaves a file that doesn't parse yet as it is", () => {
    const halfWritten = "export function f( {\n";
    const file = scratchFile(SCRATCH_IN_REPOSITORY, "half.ts", halfWritten);
    runHook("Edit", file);
    assert.equal(readFileSync(file, "utf8"), halfWritten);
});

test("leaves files git ignores alone, such as installed packages", () => {
    const buggy = "export const isMissing = (x: number) =>   x == NaN\n";
    const file = scratchFile(SCRATCH_IN_REPOSITORY, join("node_modules", "some-package", "index.ts"), buggy);
    assert.equal(runHook("Edit", file), undefined);
    assert.equal(readFileSync(file, "utf8"), buggy);
});

test("leaves files of other types alone", () => {
    const json = '{"a":1,   "b":2}\n';
    const file = scratchFile(SCRATCH_IN_REPOSITORY, "data.json", json);
    assert.equal(runHook("Write", file), undefined);
    assert.equal(readFileSync(file, "utf8"), json);
});

test("leaves files outside the repository alone", () => {
    const file = scratchFile(SCRATCH_OUTSIDE, "messy.ts", messy);
    assert.equal(runHook("Write", file), undefined);
    assert.equal(readFileSync(file, "utf8"), messy);
});
