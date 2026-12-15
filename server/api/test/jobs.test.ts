// Posting jobs: defaults, the idempotency key, tags, and refusals that name the field; a quest giver finding the jobs it
// posted; and deleting ended jobs.

import type { BoardView, CreatedKey, ErrorResponse, Job, JobPage } from "@taiverns/shared";
import { clientAwayMaxSeconds, clientAwayMinSeconds, maxTagLength, maxTags } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { addMember, adminKey, callJson, expectJson, getJob, newKey, newUser, postJob } from "./helpers";

describe("posting jobs", () => {
    it("fills in the defaults", async () => {
        const user = await newUser();
        const job = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        expect(job).toMatchObject({ pool: user.pool.id, accountId: user.account.id, keyId: user.client.id, kind: "test.echo", todos: [{ input: null, files: [] }], model: null, requirements: {}, priority: { class: "batch", value: 0 }, timeoutSeconds: null, maxAttempts: 3, clientAwaySeconds: null, idempotencyKey: null, tags: [], state: "queued", worker: null, result: null, error: null, attempts: [], endedAt: null });
    });

    it("returns the job already posted when the idempotency key comes again from the same account", async () => {
        const user = await newUser();
        const jobs = `/pools/${user.pool.id}/jobs`;
        const idempotencyKey = "turn-42";
        const first = await expectJson<Job>(201, "POST", jobs, user.client.secret, { kind: "test.echo", idempotencyKey });
        const again = await expectJson<Job>(200, "POST", jobs, user.client.secret, { kind: "test.echo", idempotencyKey });
        expect(again).toEqual(first);

        const sameAccount = await newKey(user.account.id, "client", "another quest giver", user.pool.id);
        expect((await expectJson<Job>(200, "POST", jobs, sameAccount.secret, { kind: "test.echo", idempotencyKey })).id).toBe(first.id);

        const fellow = await newUser("a fellow user");
        await addMember(user, user.pool.id, fellow);
        const fellowClient = await expectJson<CreatedKey>(201, "POST", `/accounts/${fellow.account.id}/keys`, fellow.key.secret, { role: "client", name: "the fellow's quest giver", pool: user.pool.id });
        const theirs = await expectJson<Job>(201, "POST", jobs, fellowClient.secret, { kind: "test.echo", idempotencyKey });
        expect(theirs.id).not.toBe(first.id);
    });

    it("refuses a job that doesn't fit, naming the field", async () => {
        const user = await newUser();
        const refusals: [unknown, string][] = [
            [{}, "kind"],
            [{ kind: "test.echo", todos: [{ files: ["not a hash"] }] }, "todos[0].files[0]"],
            [{ kind: "test.echo", todos: [{ input: { sha256: "not a hash", size: 2 } }] }, "todos[0].input.sha256"],
            [{ kind: "test.echo", todos: [{ input: { sha256: "a".repeat(64), size: 0 } }] }, "todos[0].input.size"],
            [{ kind: "test.echo", todos: [] }, "todos"],
            [{ kind: "test.echo", requirements: { vram: 8 } }, "requirements.vram"],
            [{ kind: "test.echo", priority: { class: "urgent" } }, "priority.class"],
            [{ kind: "test.echo", maxAttempts: 0 }, "maxAttempts"],
            [{ kind: "test.echo", timeoutSeconds: 1.5 }, "timeoutSeconds"],
            [{ kind: "test.echo", clientAwaySeconds: clientAwayMinSeconds - 1 }, "clientAwaySeconds"],
            [{ kind: "test.echo", clientAwaySeconds: clientAwayMaxSeconds + 1 }, "clientAwaySeconds"],
            [{ kind: "test.echo", tags: "a tag" }, "tags"],
            [{ kind: "test.echo", tags: Array.from({ length: maxTags + 1 }, (_, index) => `tag ${index}`) }, "tags"],
            [{ kind: "test.echo", tags: ["fine", ""] }, "tags[1]"],
            [{ kind: "test.echo", tags: ["x".repeat(maxTagLength + 1)] }, "tags[0]"],
            [{ kind: "test.echo", tags: ["two\nlines"] }, "tags[0]"],
            [{ kind: "test.echo", tags: [7] }, "tags[0]"],
        ];
        for (const [body, field] of refusals) {
            const response = await callJson<ErrorResponse>("POST", `/pools/${user.pool.id}/jobs`, user.client.secret, body);
            expect([field, response.status, response.body.error.code]).toEqual([field, 400, "invalid"]);
            expect(response.body.error.message).toContain(field);
        }
    });
});

describe("a quest giver's own jobs", () => {
    it("lists its own account's jobs, newest first, by state, and none of another account's", async () => {
        const user = await newUser();
        const jobs = `/pools/${user.pool.id}/jobs`;
        const fellow = await newUser("a fellow user");
        await addMember(user, user.pool.id, fellow);
        const fellowClient = await expectJson<CreatedKey>(201, "POST", `/accounts/${fellow.account.id}/keys`, fellow.key.secret, { role: "client", name: "the fellow's quest giver", pool: user.pool.id });
        const first = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const theirs = await postJob(user.pool.id, fellowClient.secret, { kind: "test.echo" });
        const second = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const third = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        await expectJson<Job>(200, "POST", `${jobs}/${second.id}/cancel`, user.client.secret);

        const all = await expectJson<JobPage>(200, "GET", jobs, user.client.secret);
        expect([all.jobs.map((job) => job.id), all.next]).toEqual([[third.id, second.id, first.id], null]);
        expect(all.jobs[0]?.waiting).toEqual((await getJob(user.pool.id, user.client.secret, third.id)).waiting);
        const open = await expectJson<JobPage>(200, "GET", `${jobs}?state=queued&state=leased&state=running`, user.client.secret);
        expect(open.jobs.map((job) => job.id)).toEqual([third.id, first.id]);
        const page = await expectJson<JobPage>(200, "GET", `${jobs}?limit=1&before=${third.id}`, user.client.secret);
        expect([page.jobs.map((job) => job.id), page.next]).toEqual([[second.id], second.id]);

        const sameAccount = await newKey(user.account.id, "client", "another quest giver", user.pool.id);
        expect((await expectJson<JobPage>(200, "GET", jobs, sameAccount.secret)).jobs.map((job) => job.id)).toEqual([third.id, second.id, first.id]);
        expect((await expectJson<JobPage>(200, "GET", jobs, fellowClient.secret)).jobs.map((job) => job.id)).toEqual([theirs.id]);
        expect((await callJson<ErrorResponse>("GET", `${jobs}?before=${first.id}`, fellowClient.secret)).body.error.code).toBe("invalid");
        expect((await expectJson<JobPage>(200, "GET", jobs, user.key.secret)).jobs.map((job) => job.id)).toEqual([third.id, second.id, theirs.id, first.id]);
        expect((await callJson<ErrorResponse>("GET", jobs, user.worker.secret)).status).toBe(403);
    });

    it("keeps the tags a job was posted with, each once, and lists the jobs that carry every tag asked for", async () => {
        const user = await newUser();
        const jobs = `/pools/${user.pool.id}/jobs`;
        const plain = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const first = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", tags: ["project one", "first task", "project one"] });
        const second = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", tags: ["project one", "second task"] });
        const other = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", tags: ["project two"] });
        expect([plain.tags, first.tags, second.tags, other.tags]).toEqual([[], ["project one", "first task"], ["project one", "second task"], ["project two"]]);
        expect((await getJob(user.pool.id, user.client.secret, first.id)).tags).toEqual(first.tags);

        const listed = async (search: string) => (await expectJson<JobPage>(200, "GET", `${jobs}?${search}`, user.client.secret)).jobs.map((job) => [job.id, job.tags]);
        expect(await listed(`tag=${encodeURIComponent("project one")}`)).toEqual([second, first].map((job) => [job.id, job.tags]));
        expect(await listed(`tag=${encodeURIComponent("project one")}&tag=${encodeURIComponent("second task")}`)).toEqual([[second.id, second.tags]]);
        expect(await listed(`tag=${encodeURIComponent("project one")}&tag=${encodeURIComponent("project two")}`)).toEqual([]);
        expect(await listed(`tag=${encodeURIComponent("project")}`)).toEqual([]);
        expect(await listed(`tag=${encodeURIComponent("project one")}&limit=1&before=${second.id}`)).toEqual([[first.id, first.tags]]);
        await expectJson<Job>(200, "POST", `${jobs}/${second.id}/cancel`, user.client.secret);
        expect(await listed(`tag=${encodeURIComponent("project one")}&state=queued`)).toEqual([[first.id, first.tags]]);

        const refused = await callJson<ErrorResponse>("GET", `${jobs}?tag=`, user.client.secret);
        expect([refused.status, refused.body.error.code]).toEqual([400, "invalid"]);
    });
});

describe("deleting jobs", () => {
    it("is for the job's own account key, the pool's owner's and an admin's, once the job ended", async () => {
        const owner = await newUser();
        const jobs = `/pools/${owner.pool.id}/jobs`;
        const fellow = await newUser("a fellow user");
        await addMember(owner, owner.pool.id, fellow);
        const fellowClient = await expectJson<CreatedKey>(201, "POST", `/accounts/${fellow.account.id}/keys`, fellow.key.secret, { role: "client", name: "the fellow's quest giver", pool: owner.pool.id });
        const mine = await postJob(owner.pool.id, owner.client.secret, { kind: "test.echo" });
        const theirs = await postJob(owner.pool.id, fellowClient.secret, { kind: "test.echo" });
        const another = await postJob(owner.pool.id, fellowClient.secret, { kind: "test.echo" });
        const code = async (key: string, job: Job) => (await callJson<ErrorResponse>("DELETE", `${jobs}/${job.id}`, key)).body.error.code;

        expect(await code(owner.key.secret, mine)).toBe("conflict");
        for (const job of [mine, theirs, another]) await expectJson<Job>(200, "POST", `${jobs}/${job.id}/cancel`, adminKey);
        expect(await code(owner.client.secret, mine)).toBe("forbidden");
        expect(await code(owner.worker.secret, mine)).toBe("forbidden");
        expect(await code(fellow.key.secret, mine)).toBe("forbidden");

        expect((await expectJson<Job>(200, "DELETE", `${jobs}/${mine.id}`, owner.key.secret)).id).toBe(mine.id);
        expect((await expectJson<Job>(200, "DELETE", `${jobs}/${theirs.id}`, fellow.key.secret)).id).toBe(theirs.id);
        expect(await code(fellow.key.secret, mine)).toBe("gone");
        expect((await expectJson<Job>(200, "DELETE", `${jobs}/${another.id}`, owner.key.secret)).id).toBe(another.id);
    });

    it("takes it from every list, count and view, and frees its idempotency key", async () => {
        const user = await newUser();
        const jobs = `/pools/${user.pool.id}/jobs`;
        const idempotencyKey = "turn-7";
        const kept = await postJob(user.pool.id, user.client.secret, { kind: "test.echo" });
        const deleted = await postJob(user.pool.id, user.client.secret, { kind: "test.echo", idempotencyKey });
        await expectJson<Job>(200, "POST", `${jobs}/${deleted.id}/cancel`, user.client.secret);
        const before = await expectJson<BoardView>(200, "GET", `/pools/${user.pool.id}/board`, user.key.secret);
        expect(before.recent.map((job) => job.id)).toContain(deleted.id);

        await expectJson<Job>(200, "DELETE", `${jobs}/${deleted.id}`, adminKey);
        for (const key of [user.client.secret, user.key.secret]) {
            expect((await expectJson<JobPage>(200, "GET", jobs, key)).jobs.map((job) => job.id)).toEqual([kept.id]);
            const read = await callJson<ErrorResponse>("GET", `${jobs}/${deleted.id}`, key);
            expect([read.status, read.body.error.code]).toEqual([410, "gone"]);
        }
        expect((await callJson<ErrorResponse>("POST", `${jobs}/${deleted.id}/cancel`, user.client.secret)).body.error.code).toBe("gone");
        const after = await expectJson<BoardView>(200, "GET", `/pools/${user.pool.id}/board`, user.key.secret);
        expect(after.recent.map((job) => job.id)).not.toContain(deleted.id);
        expect([after.counts.cancelled, after.lastDay.cancelled]).toEqual([before.counts.cancelled - 1, before.lastDay.cancelled - 1]);

        const again = await expectJson<Job>(201, "POST", jobs, user.client.secret, { kind: "test.echo", idempotencyKey });
        expect(again.id).not.toBe(deleted.id);
        expect((await expectJson<Job>(200, "POST", jobs, user.client.secret, { kind: "test.echo", idempotencyKey })).id).toBe(again.id);
    });
});
