// What CI checks of a push or a pull request (.github/workflows/ci.yml): what its changes could break, and nothing else.
//
//     node scripts/ci/plan.mjs <commit>
//
// from the repository's root, says what there is to check between that commit (one whose checks passed) and the checked-out one; with no
// commit, or one that is not there, everything. Run by hand it says what CI would do: `node scripts/ci/plan.mjs main`.
//
// Each part is checked whole or not at all: each takes a minute or two. Whatever is not known to be harmless runs everything, and so does
// anything unexpected while working it out. Everything runs every night all the same (.github/workflows/full.yml).
import { execFileSync } from "node:child_process";
import { appendFileSync } from "node:fs";

/** The parts CI checks, each a job of its own, with what a person reads about it. */
export const PARTS = {
    shared: "Shared types (server/shared)",
    server: "Server (Cloudflare Worker)",
    dashboard: "Dashboard",
    client: "npm client (@taiverns/client), its package, and its contract tests against wrangler dev",
    dotnet: ".NET: worker, client and plugins",
    contract: "Contract tests (.NET against wrangler dev, and against a quest giver on the npm client)",
    engines: "Engines: the pinned builds that can be checked without a GPU, for Linux and for Windows, installed and checked",
    lint: "Lint (oxlint, type-aware), and the tests of the Claude Code hook that formats and lints each file Claude edits",
};

const ALL = Object.keys(PARTS);

/** What uses the shared types: the server, the dashboard and the npm client, and the contract tests through the server. */
const USES_SHARED = ["shared", "server", "dashboard", "client", "contract"];

/** What lint reads, type-aware: every JavaScript and TypeScript file, and the tsconfigs that type them. A change to one lints, whatever else its rule runs. */
const LINTED = /\.(ts|tsx|mts|cts|js|jsx|mjs|cjs)$|(^|\/)tsconfig\.json$/;

/**
 * What a changed file could break, the first rule that matches it deciding. A file no rule matches could break anything. `null` is read by
 * the checks themselves: a change there runs everything.
 */
const RULES = [
    [/^(\.github\/actions\/|\.github\/workflows\/ci\.yml$|scripts\/ci\/)/, null],
    // The lock file holds oxlint's version too.
    [/^package(-lock)?\.json$/, [...USES_SHARED, "lint"]],
    [/^server\/shared\//, USES_SHARED],
    [/^server\/api\/test\//, ["server"]],
    // Both sets of contract tests run against the server: .NET's, and the npm client's. The Cloudflare Worker's settings, at the top, are the server's.
    [/^server\/api\/|^wrangler\.jsonc$/, ["server", "client", "contract"]],
    [/^server\/dashboard\//, ["dashboard"]],
    [/^clients\/npm\/test\//, ["client"]],
    // The .NET contract tests run a quest giver on the npm client, against the .NET worker.
    [/^clients\/npm\//, ["client", "contract"]],
    [/^workers\/dotnet\/tests\/Taiverns\.Worker\.Tests\//, ["dotnet"]],
    [/^workers\/dotnet\/tests\/Taiverns\.ContractTests\/EngineCheckTests\.cs$/, ["contract", "engines"]],
    [/^workers\/dotnet\/tests\/Taiverns\.ContractTests\//, ["contract"]],
    // What installs an engine, what starts one that is a server or runs one in a sandbox, and each plugin whose builds the engines job checks on each system.
    [/^workers\/dotnet\/Taiverns\.Worker\/(Engines\/|Sandboxes\/|Plugins\/(Unirig\/|Sa3Cpp\/|Bloodshot\/|EngineServer\.cs$))/, ["dotnet", "contract", "engines"]],
    // The peon's page is part of the worker, and the dashboard's end-to-end tests open it in a browser.
    [/^workers\/dotnet\/Taiverns\.Worker\/Page\/index\.html$/, ["dotnet", "contract", "dashboard"]],
    // The .NET client and the worker are built together, from the solution and the build's settings at the top; the worker carries the
    // kinds' contracts, which its tests hold its plugins to.
    [/^(clients|workers)\/dotnet\/|^Taiverns\.slnx$|^Directory\.Build\.props$|^kinds\/[^/]+\.json$/, ["dotnet", "contract"]],
    // Lint's rules, and the formatter's settings, which the Claude Code hook's tests format with.
    [/^(\.oxlintrc|dprint)\.json$/, ["lint"]],
    // Read by Claude Code and git alone; the Claude Code hook's code is linted, and its tests run with lint (LINTED, above).
    [/^\.claude\/(settings\.json$|hooks\/)|^\.husky\/|^\.git-blame-ignore-revs$/, []],
    // Read by people, or by what CI never runs: the nightly check, the release, the weekly engine check, the daily move to acestep.cpp's newest
    // build, the packing of Bloodshot's engine, Dependabot and what follows its pull requests' runs, the fixer of CI on main, the docs cleanup, Copier (CONTEXT.md, decision 72), a
    // cloud session's setup, and the Node version people's tools pick (CI's setup names its own).
    [/\.md$|(^|\/)\.gitignore$|^LICENSE$|^\.copier-answers\.yml$|^\.nvmrc$|^scripts\/(cloud-environment-setup(\.sh$|\.d\/)|bloodshot-engine\/)|^\.github\/workflows\/(full|release|engine-check|acestep-release|bloodshot-engine|dependabot|fix-ci|docs-cleanup)\.yml$|^\.github\/dependabot\.yml$/, []],
];

const everything = why => ({ ...Object.fromEntries(ALL.map(part => [part, true])), why });

/** What to check, `changed` being the files changed, added and taken away, as paths from the repository's root. */
export function planOf(changed) {
    const plan = { ...Object.fromEntries(ALL.map(part => [part, false])), why: "" };
    const counted = [];
    for (const file of changed) {
        const rule = RULES.find(([pattern]) => pattern.test(file));
        if (rule === undefined) return everything(`${file} changed, and what depends on it is not known`);
        const [, ruled] = rule;
        if (ruled === null) return everything(`${file} changed, which any check could depend on`);
        const parts = LINTED.test(file) ? [...ruled, "lint"] : ruled;
        for (const part of parts) plan[part] = true;
        if (parts.length > 0) counted.push(file);
    }
    plan.why = counted.length === 0 ? "nothing that is checked changed" : `${counted.length} checked file${counted.length === 1 ? "" : "s"} changed`;
    return plan;
}

const git = (...args) => execFileSync("git", args, { encoding: "utf8", maxBuffer: 1 << 28, stdio: ["ignore", "pipe", "pipe"] });

/** The plan for what changed since `base`, or everything, where that cannot be told. */
export function planSince(base) {
    if (!base) return everything("there is no commit whose checks passed to compare with");
    try {
        // With no renames: a file moved is one taken away and one added.
        return planOf(git("diff", "--name-only", "--no-renames", "--no-relative", "-z", base, "HEAD").split("\0").filter(file => file !== ""));
    } catch (error) {
        return everything(String(error.stderr || error.message).trim().split("\n")[0]);
    }
}

/** The plan, said in a few lines. */
export function said(plan) {
    return [`Why: ${plan.why}.`, ...ALL.map(part => `- ${PARTS[part]}: ${plan[part] ? "yes" : "no"}`)].join("\n");
}

if (import.meta.main) {
    const plan = planSince(process.argv[2]);
    console.log(said(plan));
    const { GITHUB_OUTPUT, GITHUB_STEP_SUMMARY } = process.env;
    if (GITHUB_STEP_SUMMARY) appendFileSync(GITHUB_STEP_SUMMARY, `### What is checked\n\n${said(plan)}\n`);
    if (GITHUB_OUTPUT) appendFileSync(GITHUB_OUTPUT, ALL.map(part => `${part}=${plan[part]}\n`).join(""));
}
