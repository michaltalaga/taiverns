// The plan's logic: what a change runs. `node --test scripts/ci/*.test.mjs`, which CI's first job runs on every push.
import assert from "node:assert/strict";
import { test } from "node:test";
import { PARTS, planOf } from "./plan.mjs";

const ALL = Object.keys(PARTS);
const running = plan => ALL.filter(part => plan[part]);

test("a change to the docs alone runs nothing", () => {
    assert.deepEqual(running(planOf(["DESIGN.md", "CONTEXT.md", "LICENSE", ".gitignore"])), []);
});

test("the nightly check, the release, the engine check, Dependabot and the docs cleanup, which CI doesn't run, run nothing", () => {
    assert.deepEqual(running(planOf([".github/workflows/full.yml", ".github/workflows/release.yml", ".github/workflows/engine-check.yml", ".github/workflows/acestep-release.yml", ".github/workflows/bloodshot-engine.yml", "scripts/bloodshot-engine/linux.Dockerfile", ".github/workflows/dependabot.yml", ".github/workflows/fix-ci.yml", ".github/dependabot.yml", ".github/workflows/docs-cleanup.yml"])), []);
});

test("what Copier, a cloud session's setup and people's Node version read, which CI doesn't, runs nothing", () => {
    assert.deepEqual(running(planOf([".copier-answers.yml", ".nvmrc", "scripts/cloud-environment-setup.sh", "scripts/cloud-environment-setup.d/10-app-dependencies.sh"])), []);
});

test("nothing changed runs nothing", () => {
    assert.deepEqual(running(planOf([])), []);
});

test("a change to the shared types runs everything that uses them", () => {
    assert.deepEqual(running(planOf(["server/shared/src/index.ts"])), ["shared", "server", "dashboard", "client", "contract", "lint"]);
});

test("the lock file counts as shared by every npm part", () => {
    assert.deepEqual(running(planOf(["package-lock.json"])), running(planOf(["server/shared/src/index.ts"])));
});

test("the server's code runs the server and both sets of contract tests, its tests the server alone", () => {
    assert.deepEqual(running(planOf(["server/api/src/board.ts"])), ["server", "client", "contract", "lint"]);
    assert.deepEqual(running(planOf(["server/api/test/jobs.test.ts"])), ["server", "lint"]);
});

test("the Cloudflare Worker's settings, at the top, count as the server's", () => {
    assert.deepEqual(running(planOf(["wrangler.jsonc"])), running(planOf(["server/api/package.json"])));
});

test("the dashboard runs the dashboard alone", () => {
    assert.deepEqual(running(planOf(["server/dashboard/src/app.tsx"])), ["dashboard", "lint"]);
});

test("the npm client runs itself and the .NET contract tests, which run a quest giver on it; its tests run the npm client alone", () => {
    for (const file of ["clients/npm/src/client.ts", "clients/npm/tsdown.config.ts"]) assert.deepEqual(running(planOf([file])), ["client", "contract", "lint"]);
    assert.deepEqual(running(planOf(["clients/npm/package.json"])), ["client", "contract"]);
    assert.deepEqual(running(planOf(["clients/npm/test/contract/jobs.test.ts", "clients/npm/test/client.test.ts"])), ["client", "lint"]);
});

test(".NET's code runs .NET and the contract tests; each set of tests runs itself", () => {
    for (const file of ["clients/dotnet/Taiverns.Client/Api.cs", "workers/dotnet/Taiverns.Worker/Program.cs", "Taiverns.slnx", "Directory.Build.props", "kinds/image.generate.json"]) assert.deepEqual(running(planOf([file])), ["dotnet", "contract"]);
    assert.deepEqual(running(planOf(["workers/dotnet/tests/Taiverns.Worker.Tests/PluginTests.cs"])), ["dotnet"]);
    assert.deepEqual(running(planOf(["workers/dotnet/tests/Taiverns.ContractTests/JobLoopTests.cs"])), ["contract"]);
});

test("what installs or starts an engine, and a plugin whose builds are checked without a GPU, check each system's build too; that check's test runs it and the contract tests", () => {
    for (const file of ["workers/dotnet/Taiverns.Worker/Engines/EngineStore.cs", "workers/dotnet/Taiverns.Worker/Plugins/Unirig/Packages/windows-x64.json", "workers/dotnet/Taiverns.Worker/Plugins/Unirig/check.py", "workers/dotnet/Taiverns.Worker/Plugins/EngineServer.cs", "workers/dotnet/Taiverns.Worker/Plugins/Sa3Cpp/Sa3CppPlugin.cs", "workers/dotnet/Taiverns.Worker/Plugins/Bloodshot/release.json", "workers/dotnet/Taiverns.Worker/Sandboxes/Bubblewrap.cs"]) assert.deepEqual(running(planOf([file])), ["dotnet", "contract", "engines"]);
    assert.deepEqual(running(planOf(["workers/dotnet/Taiverns.Worker/Plugins/TrellisCpp/MeshServerPlugin.cs"])), ["dotnet", "contract"]);
    assert.deepEqual(running(planOf(["workers/dotnet/tests/Taiverns.ContractTests/EngineCheckTests.cs"])), ["contract", "engines"]);
});

test("the peon's page runs .NET and the contract tests, and the dashboard's end-to-end tests, which open it", () => {
    assert.deepEqual(running(planOf(["workers/dotnet/Taiverns.Worker/Page/index.html"])), ["dashboard", "dotnet", "contract"]);
});

test("JavaScript and TypeScript are linted wherever they are, and so are the tsconfigs that type them", () => {
    assert.deepEqual(running(planOf(["workers/dotnet/tests/Taiverns.ContractTests/npm-quest-giver.mjs"])), ["contract", "lint"]);
    assert.deepEqual(running(planOf(["server/api/tsconfig.json"])), ["server", "client", "contract", "lint"]);
});

test("lint's rules and the formatter's settings run lint alone", () => {
    for (const file of [".oxlintrc.json", "dprint.json"]) assert.deepEqual(running(planOf([file])), ["lint"]);
});

test("the Claude Code hook runs lint, which runs its tests; what Claude Code and git alone read runs nothing", () => {
    for (const file of [".claude/hooks/formatEditedFile.ts", ".claude/hooks/formatEditedFile.test.ts"]) assert.deepEqual(running(planOf([file])), ["lint"]);
    assert.deepEqual(running(planOf([".claude/settings.json", ".husky/pre-commit", ".git-blame-ignore-revs"])), []);
});

test("changes add up", () => {
    assert.deepEqual(running(planOf(["server/dashboard/src/app.tsx", "workers/dotnet/tests/Taiverns.Worker.Tests/PluginTests.cs", "README.md"])), ["dashboard", "dotnet", "lint"]);
});

test("what the checks read runs everything", () => {
    for (const file of [".github/workflows/ci.yml", ".github/actions/setup/action.yml", "scripts/ci/plan.mjs"]) assert.deepEqual(running(planOf(["DESIGN.md", file])), ALL);
});

test("a file no rule knows runs everything", () => {
    assert.deepEqual(running(planOf(["somewhere/new.txt"])), ALL);
});

test("the plan says why", () => {
    for (const changed of [[], ["server/api/src/board.ts"], ["somewhere/new.txt"]]) assert.notEqual(planOf(changed).why, "");
});
