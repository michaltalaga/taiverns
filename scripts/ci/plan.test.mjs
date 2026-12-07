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
    assert.deepEqual(running(planOf(["npm/shared/src/index.ts"])), ["shared", "server", "dashboard", "client", "contract"]);
});

test("the lock file counts as shared by every npm part", () => {
    assert.deepEqual(running(planOf(["package-lock.json"])), running(planOf(["npm/shared/src/index.ts"])));
});

test("the server's code runs the server and both sets of contract tests, its tests the server alone", () => {
    assert.deepEqual(running(planOf(["server/src/board.ts"])), ["server", "client", "contract"]);
    assert.deepEqual(running(planOf(["server/test/jobs.test.ts"])), ["server"]);
});

test("the dashboard runs the dashboard alone", () => {
    assert.deepEqual(running(planOf(["npm/dashboard/src/app.tsx"])), ["dashboard"]);
});

test("the npm client runs the npm client alone", () => {
    assert.deepEqual(running(planOf(["npm/client/src/client.ts", "npm/client/test/contract/jobs.test.ts", "npm/client/package.json"])), ["client"]);
});

test(".NET's code runs .NET and the contract tests; each set of tests runs itself", () => {
    assert.deepEqual(running(planOf(["dotnet/src/Taiverns.Client/Api.cs"])), ["dotnet", "contract"]);
    assert.deepEqual(running(planOf(["dotnet/tests/Taiverns.Worker.Tests/PluginTests.cs"])), ["dotnet"]);
    assert.deepEqual(running(planOf(["dotnet/tests/Taiverns.ContractTests/JobLoopTests.cs"])), ["contract"]);
});

test("changes add up", () => {
    assert.deepEqual(running(planOf(["npm/dashboard/src/app.tsx", "dotnet/tests/Taiverns.Worker.Tests/PluginTests.cs", "README.md"])), ["dashboard", "dotnet"]);
});

test("what the checks read runs everything", () => {
    for (const file of [".github/workflows/ci.yml", ".github/actions/setup/action.yml", "scripts/ci/plan.mjs"]) assert.deepEqual(running(planOf(["DESIGN.md", file])), ALL);
});

test("a file no rule knows runs everything", () => {
    assert.deepEqual(running(planOf(["somewhere/new.txt"])), ALL);
});

test("the plan says why", () => {
    for (const changed of [[], ["server/src/board.ts"], ["somewhere/new.txt"]]) assert.notEqual(planOf(changed).why, "");
});
