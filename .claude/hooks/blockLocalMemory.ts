// PreToolUse hook: refuses file writes into Claude Code's local auto memory folder
// (<config dir>/projects/<project>/memory). That folder lives on one machine only;
// this repository keeps shared memory in docs/memory.md, which every session sees.
import { homedir } from "node:os";
import { isAbsolute, join, relative, resolve, sep } from "node:path";
import { readHookInput } from "./hookInput.ts";

const MEMORY_FOLDER_NAME = "memory";
const DENY_REASON = "This repository keeps memory in docs/memory.md, so every session and machine sees it. " +
    "Add the note there as one line (see CLAUDE.md), not in Claude Code's local memory folder.";

function claudeConfigDir(): string {
    return process.env["CLAUDE_CONFIG_DIR"] || join(homedir(), ".claude");
}

function isLocalMemoryPath(filePath: string): boolean {
    const pathFromProjects = relative(join(claudeConfigDir(), "projects"), resolve(filePath));
    if (pathFromProjects.startsWith("..") || isAbsolute(pathFromProjects)) return false;
    return pathFromProjects.split(sep)[1] === MEMORY_FOLDER_NAME;
}

const toolInput = (await readHookInput()).tool_input ?? {};
const targetPath = toolInput.file_path ?? toolInput.notebook_path;

if (targetPath && isLocalMemoryPath(targetPath)) {
    process.stdout.write(
        JSON.stringify({
            hookSpecificOutput: {
                hookEventName: "PreToolUse",
                permissionDecision: "deny",
                permissionDecisionReason: DENY_REASON,
            },
        }),
    );
}
