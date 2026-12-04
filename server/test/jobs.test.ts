// Posting jobs: defaults, the idempotency key, and refusals that name the field.

import type { CreatedKey, ErrorResponse, Job } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { addMember, callJson, expectJson, newKey, newPatron, postJob } from "./helpers";

describe("posting jobs", () => {
    it("fills in the defaults", async () => {
        const patron = await newPatron();
        const job = await postJob(patron.pool.id, patron.client.secret, { kind: "test.echo" });
        expect(job).toMatchObject({ pool: patron.pool.id, accountId: patron.account.id, keyId: patron.client.id, kind: "test.echo", input: null, files: [], model: null, requirements: {}, priority: { class: "batch", value: 0 }, timeoutSeconds: null, maxAttempts: 3, idempotencyKey: null, state: "queued", worker: null, result: null, error: null, attempts: [], endedAt: null });
    });

    it("returns the job already posted when the idempotency key comes again from the same account", async () => {
        const patron = await newPatron();
        const jobs = `/pools/${patron.pool.id}/jobs`;
        const idempotencyKey = "turn-42";
        const first = await expectJson<Job>(201, "POST", jobs, patron.client.secret, { kind: "test.echo", input: "first", idempotencyKey });
        const again = await expectJson<Job>(200, "POST", jobs, patron.client.secret, { kind: "test.echo", input: "second", idempotencyKey });
        expect(again).toEqual(first);

        const sameAccount = await newKey(patron.account.id, "client", "another quest giver", patron.pool.id);
        expect((await expectJson<Job>(200, "POST", jobs, sameAccount.secret, { kind: "test.echo", idempotencyKey })).id).toBe(first.id);

        const fellow = await newPatron("a fellow patron");
        await addMember(patron, patron.pool.id, fellow);
        const fellowClient = await expectJson<CreatedKey>(201, "POST", `/accounts/${fellow.account.id}/keys`, fellow.key.secret, { role: "client", name: "the fellow's quest giver", pool: patron.pool.id });
        const input = "theirs";
        const theirs = await expectJson<Job>(201, "POST", jobs, fellowClient.secret, { kind: "test.echo", input, idempotencyKey });
        expect(theirs.id).not.toBe(first.id);
        expect(theirs.input).toBe(input);
    });

    it("refuses a job that doesn't fit, naming the field", async () => {
        const patron = await newPatron();
        const refusals: [unknown, string][] = [
            [{}, "kind"],
            [{ kind: "test.echo", files: ["not a hash"] }, "files[0]"],
            [{ kind: "test.echo", requirements: { vram: 8 } }, "requirements.vram"],
            [{ kind: "test.echo", priority: { class: "urgent" } }, "priority.class"],
            [{ kind: "test.echo", maxAttempts: 0 }, "maxAttempts"],
            [{ kind: "test.echo", timeoutSeconds: 1.5 }, "timeoutSeconds"],
        ];
        for (const [body, field] of refusals) {
            const response = await callJson<ErrorResponse>("POST", `/pools/${patron.pool.id}/jobs`, patron.client.secret, body);
            expect([field, response.status, response.body.error.code]).toEqual([field, 400, "invalid"]);
            expect(response.body.error.message).toContain(field);
        }
    });
});
