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
        const first = await expectJson<Job>(201, "POST", jobs, patron.client.secret, { kind: "test.echo", input: "first", idempotencyKey: "turn-42" });
        const again = await expectJson<Job>(200, "POST", jobs, patron.client.secret, { kind: "test.echo", input: "second", idempotencyKey: "turn-42" });
        expect(again).toEqual(first);

        const sameAccount = await newKey(patron.account.id, "client", "another quest giver", patron.pool.id);
        expect((await expectJson<Job>(200, "POST", jobs, sameAccount.secret, { kind: "test.echo", idempotencyKey: "turn-42" })).id).toBe(first.id);

        const fellow = await newPatron("a fellow patron");
        await addMember(patron, patron.pool.id, fellow);
        const fellowClient = await expectJson<CreatedKey>(201, "POST", `/accounts/${fellow.account.id}/keys`, fellow.key.secret, { role: "client", name: "the fellow's quest giver", pool: patron.pool.id });
        const theirs = await expectJson<Job>(201, "POST", jobs, fellowClient.secret, { kind: "test.echo", input: "theirs", idempotencyKey: "turn-42" });
        expect(theirs.id).not.toBe(first.id);
        expect(theirs.input).toBe("theirs");
    });

    it("refuses a job that doesn't fit, naming the field", async () => {
        const patron = await newPatron();
        const refusals: [unknown, string][] = [
            [{}, "kind must be a non-empty string."],
            [{ kind: "test.echo", files: ["not a hash"] }, "files[0] must be a sha256: 64 lowercase hex digits."],
            [{ kind: "test.echo", requirements: { vram: 8 } }, "requirements.vram isn't a requirement the server knows: use gpu, vramGb or ramGb."],
            [{ kind: "test.echo", priority: { class: "urgent" } }, "priority.class must be one of interactive, batch."],
            [{ kind: "test.echo", maxAttempts: 0 }, "maxAttempts must be at least 1."],
            [{ kind: "test.echo", timeoutSeconds: 1.5 }, "timeoutSeconds must be a whole number."],
        ];
        for (const [body, message] of refusals) {
            const response = await callJson<ErrorResponse>("POST", `/pools/${patron.pool.id}/jobs`, patron.client.secret, body);
            expect([response.status, response.body.error]).toEqual([400, { code: "invalid", message }]);
        }
    });
});
