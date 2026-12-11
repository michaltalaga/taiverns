// The plan's logic: what a change runs. `node --test scripts/ci/*.test.mjs`, which CI's first job runs on every push.
import assert from "node:assert/strict";
import { test } from "node:test";
import { PARTS, planOf } from "./plan.mjs";

const ALL = Object.keys(PARTS);
const running = plan => ALL.filter(part => plan[part]);

test("a change to the docs alone runs nothing", () => {
    assert.deepEqual(running(planOf(["DESIGN.md", "CONTEXT.md", "LICENSE", ".gitignore"])), []);
});

test("the nightly check, the release and the engine check, which CI doesn't run, run nothing", () => {
    assert.deepEqual(running(planOf([".github/workflows/full.yml", ".github/workflows/release.yml", ".github/workflows/engine-check.yml"])), []);
});

test("nothing changed runs nothing", () => {
    assert.deepEqual(running(planOf([])), []);
});

test("a change to the shared types runs everything that uses them", () => {
    assert.deepEqual(running(planOf(["server/shared/src/index.ts"])), ["shared", "server", "dashboard", "client", "contract"]);
});

test("the lock file counts as shared by every npm part", () => {
    assert.deepEqual(running(planOf(["package-lock.json"])), running(planOf(["server/shared/src/index.ts"])));
});

test("the server's code runs the server and both sets of contract tests, its tests the server alone", () => {
    assert.deepEqual(running(planOf(["server/api/src/board.ts"])), ["server", "client", "contract"]);
    assert.deepEqual(running(planOf(["server/api/test/jobs.test.ts"])), ["server"]);
});

test("the dashboard runs the dashboard alone", () => {
    assert.deepEqual(running(planOf(["server/dashboard/src/app.tsx"])), ["dashboard"]);
});

test("the npm client runs itself and the .NET contract tests, which run a quest giver on it; its tests run the npm client alone", () => {
    for (const file of ["clients/npm/src/client.ts", "clients/npm/package.json", "clients/npm/tsdown.config.ts"]) assert.deepEqual(running(planOf([file])), ["client", "contract"]);
    assert.deepEqual(running(planOf(["clients/npm/test/contract/jobs.test.ts", "clients/npm/test/client.test.ts"])), ["client"]);
});

test(".NET's code runs .NET and the contract tests; each set of tests runs itself", () => {
    for (const file of ["clients/dotnet/Taiverns.Client/Api.cs", "workers/dotnet/Taiverns.Worker/Program.cs", "Taiverns.slnx", "Directory.Build.props", "kinds/image.generate.json"]) assert.deepEqual(running(planOf([file])), ["dotnet", "contract"]);
    assert.deepEqual(running(planOf(["workers/dotnet/tests/Taiverns.Worker.Tests/PluginTests.cs"])), ["dotnet"]);
    assert.deepEqual(running(planOf(["workers/dotnet/tests/Taiverns.ContractTests/JobLoopTests.cs"])), ["contract"]);
});

test("changes add up", () => {
    assert.deepEqual(running(planOf(["server/dashboard/src/app.tsx", "workers/dotnet/tests/Taiverns.Worker.Tests/PluginTests.cs", "README.md"])), ["dashboard", "dotnet"]);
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
