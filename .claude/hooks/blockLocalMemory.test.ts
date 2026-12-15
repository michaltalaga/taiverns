// Run with: node --test ".claude/hooks/*.test.ts"
import { spawnSync } from "node:child_process";
import { mkdtempSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import assert from "node:assert/strict";

const HOOK = join(import.meta.dirname, "blockLocalMemory.ts");
const CONFIG_DIR = mkdtempSync(join(tmpdir(), "claude-config-"));

function runHook(toolName: string, toolInput: Record<string, string>): string {
    const result = spawnSync(process.execPath, [HOOK], {
        input: JSON.stringify({ hook_event_name: "PreToolUse", tool_name: toolName, tool_input: toolInput }),
        env: { ...process.env, CLAUDE_CONFIG_DIR: CONFIG_DIR },
        encoding: "utf8",
    });
    assert.equal(result.status, 0, result.stderr);
    return result.stdout ? JSON.parse(result.stdout).hookSpecificOutput.permissionDecision : "no decision";
}

const memoryFile = (name: string): string => join(CONFIG_DIR, "projects", "-home-me-project", "memory", name);

test("refuses writing a note into the local memory folder", () => {
    assert.equal(runHook("Write", { file_path: memoryFile("user_prefs.md"), content: "x" }), "deny");
});

test("refuses editing the local memory index", () => {
    assert.equal(runHook("Edit", { file_path: memoryFile("MEMORY.md"), old_string: "a", new_string: "b" }), "deny");
});

test("leaves the repository's shared memory file alone", () => {
    assert.equal(runHook("Edit", { file_path: "/repo/docs/memory.md", old_string: "a", new_string: "b" }), "no decision");
});

test("leaves other files under the projects folder alone", () => {
    const transcript = join(CONFIG_DIR, "projects", "-home-me-project", "session.jsonl");
    assert.equal(runHook("Write", { file_path: transcript, content: "x" }), "no decision");
});

test("leaves a folder named memory outside Claude's config alone", () => {
    assert.equal(runHook("Write", { file_path: "/repo/projects/x/memory/a.md", content: "x" }), "no decision");
});

test("refuses notebook edits in the local memory folder", () => {
    assert.equal(runHook("NotebookEdit", { notebook_path: memoryFile("n.ipynb"), new_source: "x" }), "deny");
});
