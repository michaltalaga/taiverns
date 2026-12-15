// PostToolUse hook: formats each JavaScript or TypeScript file Claude writes in the repository with dprint, applies oxlint's safe fixes,
// and tells Claude about any lint errors left, so they are fixed while coding instead of failing CI. It never blocks or fails an edit: a
// file that doesn't parse yet is left as it is. Files git ignores (packages, builds, other worktrees) are left alone, and so is everything
// while the packages aren't installed.
import { spawnSync, type SpawnSyncReturns } from "node:child_process";
import { existsSync } from "node:fs";
import { extname, isAbsolute, join, relative, resolve } from "node:path";
import { readHookInput } from "./hookInput.ts";

const ROOT = resolve(import.meta.dirname, "..", "..");
// Run through node, not node_modules/.bin, so the hook works the same on Windows.
const TOOL_SCRIPTS = {
    dprint: join(ROOT, "node_modules", "dprint", "bin.cjs"),
    oxlint: join(ROOT, "node_modules", "oxlint", "bin", "oxlint"),
};
/** The files both tools are set up for: dprint.json formats them, .oxlintrc.json lints them. */
const EXTENSIONS = new Set([".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs"]);

type Tool = keyof typeof TOOL_SCRIPTS;

function isInsideRepository(filePath: string): boolean {
    const pathFromRoot = relative(ROOT, resolve(filePath));
    return pathFromRoot !== "" && !pathFromRoot.startsWith("..") && !isAbsolute(pathFromRoot);
}

/** dprint leaves what git ignores alone by itself, but oxlint lints any file it is named, so the hook asks git first. */
function isIgnored(filePath: string): boolean {
    return spawnSync("git", ["check-ignore", "--quiet", "--", filePath], { cwd: ROOT }).status === 0;
}

function runTool(tool: Tool, args: string[]): SpawnSyncReturns<string> {
    return spawnSync(process.execPath, [TOOL_SCRIPTS[tool], ...args], { cwd: ROOT, encoding: "utf8" });
}

/** Formats and fixes the file; returns the lint errors left, or "" when there are none. */
function formatAndFix(filePath: string): string {
    runTool("dprint", ["fmt", "--allow-no-files", "--log-level=silent", filePath]);
    const lint = runTool("oxlint", ["--fix", "--no-error-on-unmatched-pattern", filePath]);
    return lint.status === 0 ? "" : lint.stdout.trim();
}

function reportToClaude(lintErrors: string): void {
    process.stdout.write(
        JSON.stringify({
            hookSpecificOutput: {
                hookEventName: "PostToolUse",
                additionalContext: `oxlint found errors in the file you just edited. Fix them before committing:\n${lintErrors}`,
            },
        }),
    );
}

const targetPath = (await readHookInput()).tool_input?.file_path;
const toolsInstalled = Object.values(TOOL_SCRIPTS).every((script) => existsSync(script));

if (targetPath && toolsInstalled && EXTENSIONS.has(extname(targetPath).toLowerCase()) && isInsideRepository(targetPath) && existsSync(targetPath) && !isIgnored(targetPath)) {
    const lintErrors = formatAndFix(targetPath);
    if (lintErrors) reportToClaude(lintErrors);
}
