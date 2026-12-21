// The notes of a release. `node --test "scripts/ci/*.test.ts"`, which CI's first job runs on every push.
import assert from "node:assert/strict";
import { test } from "node:test";
import { type Commit, type Release, type Summariser, commitsFor, notesOf, previousRelease } from "./release-notes.ts";
import { SIDES } from "./versions.mjs";

const { dotnet, npm } = SIDES;
const commit = (files: string[], author = "Someone", message = "A change"): Commit => ({ author, message, files });
const release = (tag: string, version: number[], at: string): Release => ({ tag, version, at });

/** A summariser that records what it was given and answers as told. */
function summariser(answer: string | null): Summariser & { calls: string[] } {
    const calls: string[] = [];
    return Object.assign((_instructions: string, changes: string) => {
        calls.push(changes);
        return answer;
    }, { calls });
}

test("a side's notes take only the commits that changed what it publishes", () => {
    const worker = commit(["workers/dotnet/Taiverns.Worker/Program.cs"]);
    const client = commit(["clients/npm/src/api.ts"]);
    const elsewhere = commit(["server/dashboard/src/app.tsx", "DESIGN.md"]);
    assert.deepEqual(commitsFor(dotnet, [worker, client, elsewhere]), [worker]);
    assert.deepEqual(commitsFor(npm, [worker, client, elsewhere]), [client]);
});

test("a commit that changed only the side's tests is left out", () => {
    assert.deepEqual(commitsFor(dotnet, [commit(["workers/dotnet/tests/Taiverns.Worker.Tests/Taiverns.Worker.Tests.csproj"])]), []);
});

test("Dependabot's commits are left out", () => {
    assert.deepEqual(commitsFor(dotnet, [commit(["workers/dotnet/Taiverns.Worker/Taiverns.Worker.csproj"], "dependabot[bot]")]), []);
});

test("the previous release is the side's newest older one", () => {
    const releases = [release("dotnet-v0.5.21", [0, 5, 21], "a"), release("dotnet-v0.5.23", [0, 5, 23], "c"), release("dotnet-v0.5.22", [0, 5, 22], "b")];
    assert.equal(previousRelease(releases, "b")?.tag, "dotnet-v0.5.21");
    assert.equal(previousRelease(releases, "c")?.tag, "dotnet-v0.5.22");
    assert.equal(previousRelease(releases, "a"), null);
});

test("for a commit that is no release, the previous release is the newest", () => {
    const releases = [release("dotnet-v0.5.21", [0, 5, 21], "a"), release("dotnet-v0.5.22", [0, 5, 22], "b")];
    assert.equal(previousRelease(releases, "d")?.tag, "dotnet-v0.5.22");
});

test("the notes are the summary of the commits, then the link to them", () => {
    const summarise = summariser("- The peon closes at once on Ctrl+C.");
    const previous = release("dotnet-v0.5.22", [0, 5, 22], "b");
    const notes = notesOf("dotnet-v0.5.23", previous, [commit([], "Someone", "First"), commit([], "Someone", "Second")], "Write notes.", summarise, "https://example.com/compare");
    assert.ok(notes.startsWith("- The peon closes at once on Ctrl+C."));
    assert.ok(notes.endsWith("https://example.com/compare"));
    assert.equal(summarise.calls.length, 1);
    assert.ok(summarise.calls[0]!.indexOf("First") < summarise.calls[0]!.indexOf("Second"));
});

test("where the summary fails, the notes are the link alone", () => {
    const previous = release("dotnet-v0.5.22", [0, 5, 22], "b");
    const notes = notesOf("dotnet-v0.5.23", previous, [commit([])], "Write notes.", summariser(null), "https://example.com/compare");
    assert.ok(notes.includes("https://example.com/compare"));
    assert.ok(!notes.includes("null"));
    assert.equal(notes.split("\n").filter(line => line.trim() !== "").length, 1);
});

test("with no commits left to tell of, Claude isn't asked", () => {
    const summarise = summariser("- Anything.");
    const notes = notesOf("dotnet-v0.5.23", release("dotnet-v0.5.22", [0, 5, 22], "b"), [], "Write notes.", summarise, null);
    assert.equal(summarise.calls.length, 0);
    assert.notEqual(notes.trim(), "");
});

test("the first release asks Claude nothing", () => {
    const summarise = summariser("- Anything.");
    notesOf("dotnet-v0.1.0", null, [], "Write notes.", summarise, null);
    assert.equal(summarise.calls.length, 0);
});
