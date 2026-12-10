// The connection string: the one value a quest giver needs, read by the client with the code the dashboard makes it with
// (server/shared). Taiverns.Client's tests (ConnectionStringTests.cs) take the same strings and refuse the same ones.

import { connectionString, connectionStringVariable, parseConnectionString } from "@taiverns/shared";
import { afterEach, describe, expect, it, vi } from "vitest";
import { TaivernsClient } from "../src/client";
import { fakeFetch, jobIn, json } from "./fakes";

const key = "taiverns_Ab3-x_Yz09-QWERTYuiop_asdfghjklZXCVbnm1234567";
const pool = "0b5c1f0e-1111-4222-8333-944445555666";

/** Servers as their scheme, host and port, each with what the platform's own URL makes their origin. */
const servers: [scheme: string, host: string, port: string][] = [
    ["https", "taiverns.example", ""],
    ["http", "localhost", ":8787"],
    ["http", "127.0.0.1", ":8787"],
    ["http", "[::1]", ":8787"],
    ["https", "my-taiverns.example", ":8443"],
    ["https", "Taiverns.EXAMPLE", ""],
    ["https", "taiverns.example", ":443"],
    ["http", "taiverns.example", ":80"],
];

/** Strings that are not connection strings, each wrong in one way. */
const refused = [
    "",
    " \t\r\n",
    key,
    `https://taiverns.example/pools/${pool}`,
    `ftp://${key}@taiverns.example/pools/${pool}`,
    `HTTPS://${key}@taiverns.example/pools/${pool}`,
    `https//${key}@taiverns.example/pools/${pool}`,
    `https://${key}:a-password@taiverns.example/pools/${pool}`,
    `https://${key}@taiverns.example`,
    `https://${key}@taiverns.example/`,
    `https://${key}@taiverns.example/pools`,
    `https://${key}@taiverns.example/pools/`,
    `https://${key}@taiverns.example/pool/${pool}`,
    `https://${key}@taiverns.example/pools/${pool}/jobs`,
    `https://${key}@taiverns.example/pools/${pool}?a=1`,
    `https://${key}@taiverns.example/pools/${pool}#a`,
    `https://${key}@taiverns.example/pools/..`,
    `https://${key}@taiverns.example/pools/a%20pool`,
    `https://${key}@taiverns.example/pools/a pool`,
    `https://${key}%41@taiverns.example/pools/${pool}`,
    `https://@taiverns.example/pools/${pool}`,
    `https://${key}@@taiverns.example/pools/${pool}`,
    `https://${key}@/pools/${pool}`,
    `https://${key}@-taiverns.example/pools/${pool}`,
    `https://${key}@taiverns..example/pools/${pool}`,
    `https://${key}@taiverns.example:0/pools/${pool}`,
    `https://${key}@taiverns.example:65536/pools/${pool}`,
    `https://${key}@taiverns.example:/pools/${pool}`,
    `https://${key}@taiverns.example/pools/${pool}\nhttps://${key}@taiverns.example/pools/${pool}`,
];

afterEach(() => {
    vi.unstubAllEnvs();
});

describe("a connection string", () => {
    it("names the server, by its origin, the pool and the key it was made of", () => {
        for (const [scheme, host, port] of servers) {
            const text = `${scheme}://${key}@${host}${port}/pools/${pool}`;
            expect([text, parseConnectionString(text)]).toEqual([text, { server: new URL(`${scheme}://${host}${port}`).origin, pool, key }]);
        }
    });

    it("takes any key and pool written in URL characters that need no escaping", () => {
        for (const [madeKey, madePool] of [["a.key~with-every_mark", "a.pool~with-every_mark"], ["K", "p"]] as const) {
            expect(parseConnectionString(`https://${madeKey}@taiverns.example/pools/${madePool}`)).toMatchObject({ pool: madePool, key: madeKey });
        }
    });

    it("leaves out spaces, tabs and line ends around it, and a slash after the pool", () => {
        const text = `https://${key}@taiverns.example/pools/${pool}`;
        expect(parseConnectionString(` \t${text}/\r\n`)).toEqual(parseConnectionString(text));
    });

    it("refuses anything else, and never repeats it, since it holds the key", () => {
        for (const text of refused) {
            const failure = (() => {
                try {
                    return parseConnectionString(text);
                } catch (error) {
                    return error as Error;
                }
            })();
            expect([text, failure]).toEqual([text, expect.any(Error)]);
            expect((failure as Error).message).not.toContain(key);
        }
    });

    it("is made of a server's origin, a pool and a key, and read back as them", () => {
        for (const [scheme, host, port] of servers) {
            const origin = new URL(`${scheme}://${host}${port}`).origin;
            expect(parseConnectionString(connectionString(origin, pool, key))).toEqual({ server: origin, pool, key });
            expect(parseConnectionString(connectionString(`${origin}/`, pool, key))).toEqual({ server: origin, pool, key });
        }
    });

    it("isn't made of a server that isn't an origin, nor of a key or a pool it couldn't be read back with", () => {
        for (const [server, madePool, madeKey] of [
            ["taiverns.example", pool, key],
            ["https://taiverns.example/somewhere", pool, key],
            ["https://taiverns.example", "a pool", key],
            ["https://taiverns.example", pool, "a:key"],
            ["https://taiverns.example", pool, ""],
        ]) {
            expect(() => connectionString(server!, madePool!, madeKey!)).toThrow();
        }
    });
});

describe("a client", () => {
    it("given a connection string, calls its server, about its pool, with its key", async () => {
        const { fetch, seen } = fakeFetch(() => json(jobIn("running")));
        const client = new TaivernsClient(`http://${key}@taiverns.test:8787/pools/${pool}`, { fetch });

        await client.get("job-1");

        expect([client.server.origin, client.pool]).toEqual(["http://taiverns.test:8787", pool]);
        expect(seen[0]!.url.href).toBe(`http://taiverns.test:8787/pools/${pool}/jobs/job-1`);
        expect(seen[0]!.headers.get("Authorization")).toBe(`Bearer ${key}`);
    });

    it(`given none, reads it from ${connectionStringVariable}`, async () => {
        vi.stubEnv(connectionStringVariable, `http://${key}@taiverns.test/pools/${pool}`);
        const { fetch, seen } = fakeFetch(() => json(jobIn("running")));
        const client = new TaivernsClient(undefined, { fetch });

        await client.get("job-1");

        expect(seen[0]!.url.href).toBe(`http://taiverns.test/pools/${pool}/jobs/job-1`);
        expect(seen[0]!.headers.get("Authorization")).toBe(`Bearer ${key}`);
    });

    it(`given none, and with no ${connectionStringVariable}, says to set it`, () => {
        for (const value of [undefined, ""]) {
            vi.stubEnv(connectionStringVariable, value);
            expect(() => new TaivernsClient()).toThrow(connectionStringVariable);
        }
    });

    it("refuses a connection string that isn't one before it calls anything", () => {
        const { fetch, seen } = fakeFetch(() => json(jobIn("running")));
        for (const text of refused) expect(() => new TaivernsClient(text, { fetch })).toThrow();
        expect(seen).toHaveLength(0);
    });
});
