// The dashboard's own logic: its addresses, the words it shows, times and sizes, and telling pictures apart. The words
// themselves are the dashboard's to change: the tests check what goes into them and how they differ, not how they read.

import { clientAwayMaxSeconds, clientAwayMinSeconds, connectionString, type CreatedKey, type KeepTimes, type KeptFor, keepInputsDefaultSeconds, keepMaxSeconds, keepModelFilesDefaultSeconds, keepOutputsDefaultSeconds, keepOutputsMinSeconds, keepUnusedSeconds, type JoinLink, type Key, type Me, parseConnectionString, type PoolSettings, type Requirements, type Role, type WaitingReason, type WorkerActivity, type WorkerStatus } from "@taiverns/shared";
import { describe, expect, it } from "vitest";
import { type BucketForm, connectRequest, r2Endpoint } from "../src/buckets";
import { ago, between, bytes, duration, nearlyFull, roughDuration, share, timeOfDay } from "../src/format";
import { CLIENTS, type KeyForm, keyRequest, questGiverConnection } from "../src/key-form";
import { ALL_DOCKER_GPUS, ALL_DOWNLOADS, DOCKER_GPUS, DOTNET_TOOLS, DOWNLOADS, downloadFor, downloadUrl, HOST_FROM_CONTAINER, IMAGE, joinCommand, joinLink, joinLinkState, MCP_PORT, mcpCommand, pairCommand, TOOL_PACKAGE, toolInstallCommand } from "../src/peon-links";
import { byPower, historyPeons, joinedPeons, pairedAgain, peonControl, peonCounts, peonsToMoveTo, questPeon, replaceablePeons, servingPeons } from "../src/peons";
import { kindIcon } from "../src/kind-icons";
import { mediaHeadSize, mediaOf } from "../src/media";
import { type PoolForm, poolRequest } from "../src/pool-form";
import { keepForm, keepRequest, settingsForm, settingsRequest, shortenedTimes } from "../src/settings-form";
import { href, opens, parseRoute, peonStats, type Route, shown } from "../src/router";
import { keptAfter, keptForWords, ordinal, peonsLine, requirements, roles, versionLabel, waitingReason } from "../src/words";

describe("addresses", () => {
    const routes: Route[] = [
        { page: "home" },
        { page: "pool", poolId: "pool-1", tab: "board" },
        { page: "pool", poolId: "pool-1", tab: "workers" },
        { page: "pool", poolId: "pool-1", tab: "models" },
        { page: "pool", poolId: "pool-1", tab: "jobs" },
        { page: "pool", poolId: "pool-1", tab: "stats" },
        { page: "pool", poolId: "pool-1", tab: "stats", only: { worker: "key-2" } },
        { page: "pool", poolId: "pool-1", tab: "stats", only: { kind: "image.generate", model: "my-model v2", worker: "key/2", keyId: "key-3" } },
        { page: "pool", poolId: "pool-1", tab: "members" },
        { page: "pool", poolId: "pool-1", tab: "storage" },
        { page: "pool", poolId: "pool-1", tab: "settings" },
        { page: "pool", poolId: "a pool", tab: "board" },
        { page: "job", poolId: "pool-1", jobId: "job-7" },
        { page: "peon", poolId: "pool-1", peonId: "key/2" },
        { page: "keys" },
        { page: "account" },
        { page: "accounts" },
        { page: "pair" },
        { page: "join", code: "a code/with+its own=letters" },
    ];
    const keyOf = (role: Role): Me => ({
        role,
        admin: false,
        account: { id: "account-1", name: "my-user", email: "my-user@example.test", role: "user", createdAt: "2026-12-04T12:00:00.000Z", deletedAt: null },
        key: { id: "key-1", accountId: "account-1", role, name: "my key", pool: null, pools: role === "worker" ? ["pool-1"] : null, createdAt: "2026-12-04T12:00:00.000Z", revokedAt: null, signedInWith: null },
        pools: ["pool-1"],
    });
    const admin: Me = { ...keyOf("account"), admin: true, account: { ...keyOf("account").account, role: "admin" } };
    const others = Object.keys(roles) as Role[];
    const unknown = parseRoute("#/cellar");

    it("reads each page from its address, and writes it back", () => {
        for (const route of routes) expect([route, parseRoute(href(route))]).toEqual([route, route]);
        expect(new Set(routes.map(href)).size).toBe(routes.length);
    });

    it("opens a peon's stats as its tAIvern's Stats tab, narrowed to it", () => {
        expect(parseRoute(peonStats("pool-1", "key-2"))).toEqual({ page: "pool", poolId: "pool-1", tab: "stats", only: { worker: "key-2" } });
    });

    it("reads an address a person typed or bookmarked", () => {
        expect(parseRoute("")).toEqual({ page: "home" });
        expect(parseRoute("#/pools/pool-1/cellar")).toEqual({ page: "notFound" });
        expect(parseRoute("#/pools/a%20pool")).toEqual({ page: "pool", poolId: "a pool", tab: "board" });
        expect(parseRoute("#/pools/pool-1/jobs/job-7")).toEqual({ page: "job", poolId: "pool-1", jobId: "job-7" });
        expect(parseRoute("#/pools/pool-1/stats/client/key-3/worker/key-2")).toEqual({ page: "pool", poolId: "pool-1", tab: "stats", only: { keyId: "key-3", worker: "key-2" } });
        for (const wrong of ["#/pools/pool-1/stats/worker", "#/pools/pool-1/stats/cellar/key-2", "#/pools/pool-1/stats/worker/key-2/worker/key-3", "#/pools/pool-1/jobs/job-7/worker/key-2"]) expect([wrong, parseRoute(wrong)]).toEqual([wrong, { page: "notFound" }]);
    });

    it("shows an admin every page", () => {
        for (const route of routes) expect([route, opens(admin, route), shown(admin, route)]).toEqual([route, true, route]);
    });

    it("shows anyone else the users' page as no page at all, the same as an address that names none", () => {
        const accounts = parseRoute(href({ page: "accounts" }));
        expect(others.length).toBeGreaterThan(0);
        for (const role of others) expect([role, opens(keyOf(role), accounts), shown(keyOf(role), accounts)]).toEqual([role, false, unknown]);
    });

    it("shows anyone else every other page as it is", () => {
        for (const role of others) {
            for (const route of routes.filter((route) => route.page !== "accounts")) expect([role, route, opens(keyOf(role), route), shown(keyOf(role), route)]).toEqual([role, route, true, route]);
        }
    });
});

describe("connecting a bucket", () => {
    const filled: BucketForm = { kind: "r2", accountId: "my-account", endpoint: "", bucket: "my-bucket", accessKeyId: "my-key-id", secretAccessKey: "my-secret", region: "" };

    it("finds R2's endpoint from the account, and sends nothing that isn't filled in", () => {
        const r2 = connectRequest(filled)!;
        expect(new URL(r2.endpoint).origin).toBe(r2.endpoint);
        expect(new URL(r2.endpoint).hostname.startsWith(`${filled.accountId}.`)).toBe(true);
        expect([r2.bucket, r2.accessKeyId, r2.secretAccessKey, r2.region]).toEqual([filled.bucket, filled.accessKeyId, filled.secretAccessKey, undefined]);
        for (const field of ["accountId", "bucket", "accessKeyId", "secretAccessKey"] as const) expect([field, connectRequest({ ...filled, [field]: " " })]).toEqual([field, null]);
    });

    it("takes another store's endpoint as typed, without a trailing slash, and its region when one is given", () => {
        const s3 = { ...filled, kind: "s3" as const, endpoint: "http://192.0.2.10:9000/", region: "my-region" };
        expect(connectRequest(s3)).toMatchObject({ endpoint: "http://192.0.2.10:9000", region: s3.region });
        expect(connectRequest({ ...s3, region: "" })!.region).toBeUndefined();
        expect(connectRequest({ ...s3, endpoint: "" })).toBeNull();
        expect(r2Endpoint(filled.accountId)).not.toBe(r2Endpoint("another-account"));
    });
});

describe("making a key", () => {
    const filled: KeyForm = { role: "client", name: " My image app ", pool: "pool-1", pools: ["pool-2", "pool-3"] };

    it("sends a quest giver key's tAIvern, and waits for one", () => {
        expect(keyRequest(filled)).toEqual({ role: filled.role, name: filled.name.trim(), pool: filled.pool });
        expect(keyRequest({ ...filled, pool: "" })).toBeNull();
    });

    it("sends the tAIverns a peon key joins, once each, and none for it is fine", () => {
        expect(keyRequest({ ...filled, role: "worker", pools: [...filled.pools, ...filled.pools] })).toEqual({ role: "worker", name: filled.name.trim(), pools: filled.pools });
        expect(keyRequest({ ...filled, role: "worker", pools: [] })).toEqual({ role: "worker", name: filled.name.trim(), pools: [] });
    });

    it("sends no tAIvern for an account key, even one left chosen", () => {
        expect(keyRequest({ ...filled, role: "account" })).toEqual({ role: "account", name: filled.name.trim() });
    });

    it("waits for a name", () => {
        for (const role of ["worker", "client", "account"] as const) expect([role, keyRequest({ ...filled, role, name: " " })]).toEqual([role, null]);
    });

    describe("a new quest giver key's connection string", () => {
        const created: CreatedKey = { id: "key-1", accountId: "account-1", role: "client", name: "My image app", pool: "0b5c1f0e-1111-4222-8333-944445555666", pools: null, createdAt: "2026-12-04T12:00:00.000Z", revokedAt: null, signedInWith: null, secret: "taiverns_Ab3-x_Yz09-QWERTYuiop_asdfghjklZXCVbnm1234567" };

        it("is what the clients read as this server, the key's tAIvern and the key", () => {
            for (const origin of ["https://taiverns.example", "http://localhost:5173", "http://127.0.0.1:8787", "http://[::1]:8787", "https://my-taiverns.example:8443"]) {
                const connection = questGiverConnection(origin, created);
                expect([origin, connection === null ? null : parseConnectionString(connection)]).toEqual([origin, { server: origin, pool: created.pool, key: created.secret }]);
            }
        });

        it("is none for any other key", () => {
            for (const role of ["worker", "account"] as const) expect([role, questGiverConnection("https://taiverns.example", { ...created, role, pool: null })]).toEqual([role, null]);
        });
    });

    it("goes to a project with a client, each added by its own package", () => {
        for (const client of CLIENTS) expect([client.platform, client.install.split(" ")]).toEqual([client.platform, expect.arrayContaining([client.name])]);
        expect(new Set(CLIENTS.map((client) => client.platform)).size).toBe(CLIENTS.length);
    });
});

describe("opening a tAIvern", () => {
    const own = "account-1";
    const filled: PoolForm = { name: " My machines ", public: true, owner: own };

    it("opens it as the opener's own, naming no owner", () => {
        expect(poolRequest(filled, own)).toEqual({ name: filled.name.trim(), public: filled.public });
    });

    it("names another owner an admin chose", () => {
        const theirs = { ...filled, owner: "account-2" };
        expect(poolRequest(theirs, own)).toEqual({ name: filled.name.trim(), public: filled.public, ownerAccountId: theirs.owner });
    });

    it("waits for a name", () => {
        expect(poolRequest({ ...filled, name: " " }, own)).toBeNull();
    });
});

describe("a tAIvern's settings", () => {
    const keepNone = { keepInputsSeconds: null, keepOutputsSeconds: null, keepModelFilesSeconds: null };

    it("fills the form with the settings, and sends back what it shows unchanged", () => {
        for (const away of [null, 90 * 60, 90]) {
            const settings: PoolSettings = { clientAwaySeconds: away, ...keepNone };
            expect([away, settingsRequest(settingsForm(settings))]).toEqual([away, { clientAwaySeconds: away }]);
        }
    });

    it("sends minutes as seconds, and nothing typed as the server's default", () => {
        expect(settingsRequest({ clientAwayMinutes: " 30 " })).toEqual({ clientAwaySeconds: 30 * 60 });
        expect(settingsRequest({ clientAwayMinutes: " " })).toEqual({ clientAwaySeconds: null });
    });

    it("waits for a number of minutes within the server's bounds", () => {
        for (const typed of ["an hour", "-5", String(clientAwayMinSeconds / 60 / 2), String(clientAwayMaxSeconds / 60 + 1)]) expect([typed, settingsRequest({ clientAwayMinutes: typed })]).toEqual([typed, null]);
        for (const seconds of [clientAwayMinSeconds, clientAwayMaxSeconds]) expect(settingsRequest({ clientAwayMinutes: String(seconds / 60) })).toEqual({ clientAwaySeconds: seconds });
    });
});

describe("how long a tAIvern's bucket keeps files", () => {
    const day = 24 * 60 * 60;
    const defaults: KeepTimes = { inputsSeconds: keepInputsDefaultSeconds, outputsSeconds: keepOutputsDefaultSeconds, modelFilesSeconds: keepModelFilesDefaultSeconds, unusedSeconds: keepUnusedSeconds };

    it("fills the form with the times, and sends back what it shows unchanged", () => {
        for (const times of [
            { keepInputsSeconds: null, keepOutputsSeconds: null, keepModelFilesSeconds: null },
            { keepInputsSeconds: 0, keepOutputsSeconds: 90 * day, keepModelFilesSeconds: day / 2 },
        ]) expect(keepRequest(keepForm({ clientAwaySeconds: 600, ...times }))).toEqual(times);
    });

    it("sends days as seconds, each on its own, and nothing typed as the server's default", () => {
        expect(keepRequest({ inputsDays: " 2 ", outputsDays: "", modelFilesDays: "0.5" })).toEqual({ keepInputsSeconds: 2 * day, keepOutputsSeconds: null, keepModelFilesSeconds: day / 2 });
    });

    it("waits for days within the server's bounds: loot kept long enough to collect, nothing past ten years", () => {
        const fine = { inputsDays: "", outputsDays: "", modelFilesDays: "" };
        for (const change of [{ inputsDays: "a week" }, { inputsDays: "-1" }, { modelFilesDays: String(keepMaxSeconds / day + 1) }, { outputsDays: "0" }, { outputsDays: String(keepOutputsMinSeconds / day / 2) }]) expect([change, keepRequest({ ...fine, ...change })]).toEqual([change, null]);
        expect(keepRequest({ inputsDays: "0", outputsDays: String(keepOutputsMinSeconds / day), modelFilesDays: String(keepMaxSeconds / day) })).toEqual({ keepInputsSeconds: 0, keepOutputsSeconds: keepOutputsMinSeconds, keepModelFilesSeconds: keepMaxSeconds });
    });

    it("tells which times a change shortens, the server's default counting as the time when none is set", () => {
        const now: KeepTimes = { ...defaults, inputsSeconds: 2 * defaults.inputsSeconds };
        expect(shortenedTimes(now, { keepInputsSeconds: null, keepOutputsSeconds: defaults.outputsSeconds, keepModelFilesSeconds: defaults.modelFilesSeconds + 1 }, defaults)).toEqual(["inputs"]);
        expect(shortenedTimes(defaults, { keepInputsSeconds: defaults.inputsSeconds, keepOutputsSeconds: defaults.outputsSeconds - 1, keepModelFilesSeconds: 0 }, defaults)).toEqual(["loot", "model files"]);
        expect(shortenedTimes(defaults, { keepInputsSeconds: null, keepOutputsSeconds: null, keepModelFilesSeconds: null }, defaults)).toEqual([]);
    });

    it("says each reason a file goes in its own words, and each time with what it counts from", () => {
        const reasons: KeptFor[] = ["input", "output", "model", "unused"];
        expect(new Set(reasons.map((reason) => keptForWords[reason])).size).toBe(reasons.length);
        const event = "the quest ends";
        const times = [0, 1, 60, 3600, 2 * 3600, day, 30 * day, 90 * 60];
        const said = times.map((seconds) => keptAfter(seconds, event));
        for (const words of said) expect(words).toContain(event);
        expect(new Set(said).size).toBe(times.length);
        for (const seconds of [2 * 3600, 30 * day]) expect(keptAfter(seconds, event)).toContain(String(seconds / (seconds % day === 0 ? day : 3600)));
    });
});

describe("join links", () => {
    const origin = "https://taiverns.example";
    const code = "a code/with+its own=letters";

    it("open the page that says what to run, with the code where a browser never sends it", () => {
        const link = new URL(joinLink(origin, code));
        expect(link.origin).toBe(origin);
        expect(parseRoute(link.hash)).toEqual({ page: "join", code });
        expect(decodeURIComponent(link.pathname + link.search)).not.toContain(code);
    });

    it("go whole into the command the machine runs", () => {
        const link = joinLink(origin, code);
        expect(joinCommand(link).endsWith(` ${link}`)).toBe(true);
        expect(joinCommand(link).split(" ").length).toBe(4);
    });

    it("work until they expire, unless a machine used one first", () => {
        const made: JoinLink = { id: "link-1", pool: "pool-1", accountId: "account-1", createdAt: "2026-12-07T12:00:00.000Z", expiresAt: "2026-12-07T13:00:00.000Z", usedAt: null, machine: null, keyId: null };
        const expires = Date.parse(made.expiresAt);
        expect([joinLinkState(made, expires - 1), joinLinkState(made, expires)]).toEqual(["unused", "expired"]);
        const used = { ...made, usedAt: "2026-12-07T12:30:00.000Z", machine: "the attic PC", keyId: "key-1" };
        expect([joinLinkState(used, expires - 1), joinLinkState(used, expires)]).toEqual(["used", "used"]);
    });
});

describe("the peon's download", () => {
    const agents = {
        windows: "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36",
        mac: "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15",
        linux: "Mozilla/5.0 (X11; Linux x86_64; rv:140.0) Gecko/20100101 Firefox/140.0",
        linuxArm: "Mozilla/5.0 (X11; Linux aarch64; rv:140.0) Gecko/20100101 Firefox/140.0",
    } as const;

    it("is the one for the browser's system", () => {
        for (const [system, agent] of Object.entries(agents)) expect([system, downloadFor(undefined, agent)]).toEqual([system, DOWNLOADS[system as keyof typeof agents]]);
    });

    it("takes the browser's platform where it gives one", () => {
        expect(downloadFor("Windows", "Mozilla/5.0")).toBe(DOWNLOADS.windows);
        expect(downloadFor("macOS", "Mozilla/5.0")).toBe(DOWNLOADS.mac);
    });

    it("is none for a phone or a tablet, which runs no peon, nor for a system it can't tell", () => {
        expect(downloadFor("Android", "Mozilla/5.0 (Linux; Android 15; Pixel 9) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Mobile Safari/537.36")).toBeNull();
        expect(downloadFor(undefined, "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1")).toBeNull();
        expect(downloadFor(undefined, "Mozilla/5.0")).toBeNull();
    });

    it("is the newest release's file, a file of its own for each system", () => {
        for (const download of ALL_DOWNLOADS) expect(new URL(downloadUrl(download)).pathname.endsWith(`/releases/latest/download/${download.file}`)).toBe(true);
        expect(new Set(ALL_DOWNLOADS.map((download) => download.file)).size).toBe(ALL_DOWNLOADS.length);
    });

    it("is what the commands run, with the join link or the server whole", () => {
        const origin = "https://taiverns.example";
        const link = joinLink(origin, "a code");
        for (const download of ALL_DOWNLOADS) {
            for (const [command, ending] of [[joinCommand(link, download), link], [pairCommand(origin, download), origin]] as const) {
                expect(command).toContain(download.file);
                expect(command.endsWith(` ${ending}`)).toBe(true);
            }
        }
    });
});

describe("the peon as the .NET tool", () => {
    const origin = "https://taiverns.example";
    const link = joinLink(origin, "a code");

    it("runs the commands with the join link or the server whole, either way", () => {
        for (const tool of Object.values(DOTNET_TOOLS)) {
            expect(joinCommand(link, tool).endsWith(` ${link}`)).toBe(true);
            expect(pairCommand(origin, tool).endsWith(` ${origin}`)).toBe(true);
        }
    });

    it("installed, is the command the dashboard names when it knows no way", () => {
        expect(joinCommand(link, DOTNET_TOOLS.install)).toBe(joinCommand(link));
        expect(pairCommand(origin, DOTNET_TOOLS.install)).toBe(pairCommand(origin));
        expect(toolInstallCommand).toContain(TOOL_PACKAGE);
    });

    it("run by dnx, is fetched by its package, and gets the worker's arguments after --, which dnx would otherwise take as its own", () => {
        for (const [run, installed] of [
            [joinCommand(link, DOTNET_TOOLS.run), joinCommand(link, DOTNET_TOOLS.install)],
            [pairCommand(origin, DOTNET_TOOLS.run), pairCommand(origin, DOTNET_TOOLS.install)],
        ]) {
            const words = run!.split(" ");
            const separator = words.indexOf("--");
            expect(words.indexOf(TOOL_PACKAGE)).toBeGreaterThanOrEqual(0);
            expect(separator).toBeGreaterThan(words.indexOf(TOOL_PACKAGE));
            // The installed tool's command is the program, then the worker's arguments: the same arguments follow the --.
            expect(words.slice(separator + 1)).toEqual(installed!.split(" ").slice(1));
        }
    });
});

describe("the peon as the Docker image", () => {
    const origin = "https://taiverns.example";
    const link = joinLink(origin, "a code");

    it("runs the image, handed the GPU chosen, with the worker's arguments after it, as the installed tool's follow its command", () => {
        for (const gpu of ALL_DOCKER_GPUS) {
            for (const [docker, installed] of [
                [joinCommand(link, gpu), joinCommand(link, DOTNET_TOOLS.install)],
                [pairCommand(origin, gpu), pairCommand(origin, DOTNET_TOOLS.install)],
            ]) {
                const words = docker!.split(" ");
                expect(docker).toContain(` ${gpu.flags} `);
                expect(words.slice(words.indexOf(IMAGE) + 1)).toEqual(installed!.split(" ").slice(1));
            }
        }
    });

    it("hands each GPU to the container its own way", () => {
        expect(new Set(ALL_DOCKER_GPUS.map((gpu) => gpu.flags)).size).toBe(ALL_DOCKER_GPUS.length);
        expect(ALL_DOCKER_GPUS).toContain(DOCKER_GPUS.nvidia);
    });

    it("reaches a server on this machine's localhost from inside the container, where localhost is the container's own", () => {
        for (const local of ["http://localhost:8797", "http://127.0.0.1:8797", "http://[::1]:8797"]) {
            const fromContainer = local.replace(new URL(local).hostname, HOST_FROM_CONTAINER);
            expect(joinCommand(joinLink(local, "a code"), DOCKER_GPUS.nvidia).endsWith(` ${joinLink(fromContainer, "a code")}`)).toBe(true);
            expect(pairCommand(local, DOCKER_GPUS.nvidia).endsWith(` ${fromContainer}`)).toBe(true);
            // The other ways run on the machine itself, where localhost is the server's.
            expect(pairCommand(local, DOTNET_TOOLS.install).endsWith(` ${local}`)).toBe(true);
        }
    });

    it("leaves a server elsewhere as it is, a name that only starts like localhost too", () => {
        for (const elsewhere of [origin, "https://localhost.example"]) {
            expect(pairCommand(elsewhere, DOCKER_GPUS.nvidia)).toBe(pairCommand(origin, DOCKER_GPUS.nvidia).replace(origin, elsewhere));
            expect(pairCommand(elsewhere, DOCKER_GPUS.nvidia)).not.toContain(HOST_FROM_CONTAINER);
        }
    });
});

describe("taiverns mcp", () => {
    const origin = "https://taiverns.example";
    const connection = connectionString(origin, "0b5c1f0e-1111-4222-8333-944445555666", "taiverns_Ab3-x_Yz09-QWERTYuiop_asdfghjklZXCVbnm1234567");
    const ways = [...ALL_DOWNLOADS, ...Object.values(DOTNET_TOOLS)];
    /** The words of a command after an option, unquoted. */
    const after = (command: string, option: string) => {
        const words = command.split(" ");
        return words[words.indexOf(option) + 1]!.replace(/^'(.*)'$/, "$1");
    };
    const before = (command: string, words: string) => command.slice(0, command.indexOf(words));

    it("starts with the connection string whole, as a server on its port, every way tAIverns comes but the Docker image", () => {
        for (const way of ways) {
            const command = mcpCommand(connection, way);
            expect([way, after(command, "--url"), Number(after(command, "--port"))]).toEqual([way, connection, MCP_PORT]);
        }
    });

    it("runs the program the peon's commands run, got the same way", () => {
        const link = joinLink(origin, "a code");
        for (const way of [null, ...ways]) expect([way, before(mcpCommand(connection, way), " mcp ")]).toEqual([way, before(joinCommand(link, way), " worker ")]);
    });
});

describe("words", () => {
    const reasons: WaitingReason[] = ["noWorkers", "noPlugin", "requirements", "busy"];
    const needs: Requirements = { gpu: ["cuda"], vramGb: 24 };

    it("says why a quest waits, a different sentence for each reason", () => {
        expect(new Set(reasons.map((reason) => waitingReason(reason, "image.edit", needs))).size).toBe(reasons.length);
    });

    it("names the quest's kind, and what it needs, where they are why it waits", () => {
        const kind = "mesh.generate";
        expect(waitingReason("noPlugin", kind, {})).toContain(kind);
        expect(waitingReason("requirements", kind, needs)).toContain(kind);
        expect(waitingReason("requirements", kind, needs)).toContain(requirements(needs)!);
        for (const reason of ["noWorkers", "busy"] as const) expect([reason, waitingReason(reason, kind, needs)]).toEqual([reason, waitingReason(reason, "image.edit", {})]);
    });

    it("names the model a quest waits for a plugin for, and its version", () => {
        const model = versionLabel({ name: "my-image-model", version: 3 });
        expect([model.includes("my-image-model"), model.includes("3")]).toEqual([true, true]);
        expect(versionLabel({ name: "my-image-model", version: 4 })).not.toBe(model);
        expect(waitingReason("noPlugin", "image.edit", {}, model)).toContain(model);
    });

    it("says what a quest needs, part by part", () => {
        const backends = ["cuda", "vulkan"];
        const gpu: Requirements = { gpu: backends, vramGb: 8 };
        const ram: Requirements = { ramGb: 16 };
        expect(requirements({})).toBeNull();
        const both = requirements({ ...gpu, ...ram })!;
        for (const part of [requirements(gpu)!, requirements(ram)!, ...backends, String(gpu.vramGb), String(ram.ramGb)]) expect([part, both.includes(part)]).toEqual([part, true]);
        expect(requirements({ ramGb: 4 })).not.toBe(requirements({ vramGb: 4 }));
    });

    it("counts places in line", () => {
        const suffix = (position: number) => {
            const said = ordinal(position);
            expect([position, said.startsWith(String(position))]).toEqual([position, true]);
            return said.slice(String(position).length);
        };
        expect(new Set([1, 2, 3, 4].map(suffix)).size).toBe(4);
        expect([11, 12, 13, 14, 111, 112].map(suffix)).toEqual(Array(6).fill(suffix(4)));
        expect([21, 22, 23, 24, 102].map(suffix)).toEqual([1, 2, 3, 4, 2].map(suffix));
    });
});

describe("a tAIvern's peons", () => {
    const poolId = "pool-1";
    const peon = (id: string, change: Partial<Key> = {}): Key => ({ id, accountId: "account-1", role: "worker", name: `peon ${id}`, pool: null, pools: [poolId], createdAt: "2026-12-04T12:00:00.000Z", revokedAt: null, signedInWith: null, ...change });
    const connected = (id: string, activity: WorkerActivity = "idle") => ({ id, activity });

    it("counts a peon that has joined but never connected as joined, not online", () => {
        expect(peonCounts([peon("a")], [], poolId)).toEqual({ joined: 1, online: 0, working: 0 });
    });

    it("leaves out the keys that haven't joined it: revoked ones, those that serve other tAIverns, and quest givers'", () => {
        const keys = [peon("a"), peon("revoked", { revokedAt: "2026-12-05T12:00:00.000Z" }), peon("elsewhere", { pools: [] }), peon("quest giver", { role: "client", pool: poolId, pools: null })];
        expect(joinedPeons(keys, poolId).map((key) => key.id)).toEqual(["a"]);
    });

    it("counts a peon still on the board that has left the tAIvern neither as joined nor as online", () => {
        expect(peonCounts([peon("a", { pools: [] })], [connected("a", "offline")], poolId)).toEqual({ joined: 0, online: 0, working: 0 });
    });

    it("counts a connected peon as joined before the list of keys shows it", () => {
        expect(peonCounts([], [connected("a")], poolId)).toEqual({ joined: 1, online: 1, working: 0 });
    });

    it("counts each peon once, and those on a quest among those online", () => {
        expect(peonCounts([peon("a"), peon("b"), peon("c")], [connected("a", "working"), connected("b", "busy"), connected("c", "offline")], poolId)).toEqual({ joined: 3, online: 2, working: 1 });
    });

    it("shows those that have joined it, and a connected one before the list of keys does, but none that left it or was deleted", () => {
        const keys = [peon("joined"), peon("left", { pools: [] }), peon("deleted", { revokedAt: "2026-12-05T12:00:00.000Z" })];
        const workers = [connected("joined", "offline"), connected("left", "offline"), connected("deleted", "offline"), connected("new")];
        expect(servingPeons(keys, workers, poolId).map((worker) => worker.id)).toEqual(["joined", "new"]);
    });

    it("are controlled by their own user alone, while online, and once they answer for it", () => {
        const mine = { accountId: "account-1", activity: "working", servesPage: true } as const;
        const control = (change: Partial<Pick<WorkerStatus, "accountId" | "activity" | "servesPage">> = {}) => peonControl({ ...mine, ...change }, mine.accountId);
        expect([control(), control({ activity: "idle" }), control({ activity: "busy" })]).toEqual(["ready", "ready", "ready"]);
        expect([control({ accountId: "account-2" }), control({ accountId: "account-2", activity: "offline" })]).toEqual(["notYours", "notYours"]);
        // Whether it answers for its page counts once it is here: updated meanwhile, it says so as it connects.
        expect([control({ activity: "offline", servesPage: false }), control({ activity: "connecting", servesPage: false })]).toEqual(["offline", "connecting"]);
        expect(control({ servesPage: false })).toBe("needsUpdate");
    });

    describe("in order of power", () => {
        type Ranked = Pick<WorkerStatus, "id" | "activity" | "machine" | "lastSeenAt">;
        const gpu = (vramTotalGb: number) => ({ name: "my-gpu", backends: ["cuda"], vramTotalGb, vramFreeGb: vramTotalGb });
        const ranked = (id: string, vram: number[], change: Partial<Ranked> = {}): Ranked => ({ id, activity: "idle", machine: { gpus: vram.map(gpu), ramTotalGb: 32, ramFreeGb: 16 }, lastSeenAt: "2026-12-04T12:00:00.000Z", ...change });
        const nameOf = (id: string) => `peon ${id}`;
        const order = (workers: Ranked[]) => byPower(workers, nameOf).map((worker) => worker.id);

        it("puts the peon with the most GPU memory first, counting all its GPUs", () => {
            expect(order([ranked("small", [8]), ranked("two", [12, 12]), ranked("big", [16])])).toEqual(["two", "big", "small"]);
        });

        it("puts a peon with no GPU, or that hasn't said what its machine is, after those with one", () => {
            expect(order([ranked("cpu", []), ranked("unknown", [], { machine: null }), ranked("gpu", [4])])[0]).toBe("gpu");
        });

        it("keeps the same order whatever the peons are doing and whenever they were last heard from", () => {
            const before = [ranked("a", [8], { activity: "working" }), ranked("b", [24], { activity: "idle", lastSeenAt: "2026-12-04T12:00:01.000Z" }), ranked("c", [8], { activity: "busy" })];
            const after = [ranked("c", [8], { activity: "working", lastSeenAt: "2026-12-04T12:00:09.000Z" }), ranked("b", [24], { activity: "working" }), ranked("a", [8], { activity: "idle" })];
            expect(order(after)).toEqual(order(before));
        });

        it("orders peons with as much GPU memory by name", () => {
            expect(order([ranked("b", [8]), ranked("a", [8])])).toEqual(["a", "b"]);
        });

        it("puts the offline peons after the connected ones, however much GPU memory they have", () => {
            expect(order([ranked("gone", [48], { activity: "offline" }), ranked("here", [8], { activity: "connecting" })])).toEqual(["here", "gone"]);
        });

        it("leaves the board's own list as it was", () => {
            const workers = [ranked("small", [8]), ranked("big", [16])];
            byPower(workers, nameOf);
            expect(workers.map((worker) => worker.id)).toEqual(["small", "big"]);
        });
    });

    it("says that no peon has joined differently from no peon being online, and how many are on a quest", () => {
        const none = peonsLine({ joined: 0, online: 0, working: 0 });
        const offline = peonsLine({ joined: 2, online: 0, working: 0 });
        expect(offline).not.toBe(none);
        expect(peonsLine({ joined: 2, online: 2, working: 0 })).not.toBe(offline);
        expect(peonsLine({ joined: 3, online: 3, working: 2 })).toContain("2");
    });

    describe("those its history can be shown by", () => {
        const nameOf = (id: string) => `peon ${id}`;

        it("are those that have joined it and those its board has seen, each once, by name", () => {
            expect(historyPeons([peon("b"), peon("c")], [connected("a", "offline"), connected("b")], poolId, nameOf)).toEqual(["a", "b", "c"]);
        });

        it("leave out quest givers, and peons it has never seen that serve other tAIverns or are revoked", () => {
            const keys = [peon("elsewhere", { pools: [] }), peon("revoked", { revokedAt: "2026-12-05T12:00:00.000Z" }), peon("quest giver", { role: "client", pool: poolId, pools: null })];
            expect(historyPeons(keys, [], poolId, nameOf)).toEqual([]);
        });
    });

    describe("a machine that asks to be paired", () => {
        it("may take the place of the user's peons that aren't revoked, wherever they serve, and of no quest giver", () => {
            const keys = [peon("a"), peon("elsewhere", { pools: [] }), peon("revoked", { revokedAt: "2026-12-05T12:00:00.000Z" }), peon("quest giver", { role: "client", pool: poolId, pools: null })];
            expect(replaceablePeons(keys).map((key) => key.id)).toEqual(["a", "elsewhere"]);
        });

        it("is most likely the one peon named as it is, in any case", () => {
            expect(pairedAgain([peon("a", { name: "GAMING-PC" }), peon("b", { name: "laptop" })], "gaming-pc")?.id).toBe("a");
        });

        it("is no peon in particular where none is named as it is, or two are", () => {
            expect(pairedAgain([peon("a", { name: "laptop" })], "GAMING-PC")).toBeNull();
            expect(pairedAgain([peon("native", { name: "GAMING-PC" }), peon("docker", { name: "GAMING-PC" })], "GAMING-PC")).toBeNull();
        });
    });

    it("lets what a deleted peon ran move to its user's others that have joined it, and to no one else's", () => {
        const keys = [peon("deleted"), peon("other"), peon("another user's", { accountId: "account-2" }), peon("elsewhere", { pools: [] }), peon("revoked", { revokedAt: "2026-12-05T12:00:00.000Z" })];
        expect(peonsToMoveTo(keys, { id: "deleted", accountId: "account-1" }, poolId).map((key) => key.id)).toEqual(["other"]);
    });

    describe("the peon a quest's row names", () => {
        const ended = "2026-12-04T12:00:00.000Z";

        it("is the one on it now", () => {
            expect(questPeon({ worker: "now", lastWorker: "now", endedAt: null })).toBe("now");
        });

        it("is, once it has ended, the one that ran its last try", () => {
            expect(questPeon({ worker: null, lastWorker: "last", endedAt: ended })).toBe("last");
        });

        it("is none while it waits for another try, nor for one that ended before any peon took it", () => {
            expect(questPeon({ worker: null, lastWorker: "lost it", endedAt: null })).toBeNull();
            expect(questPeon({ worker: null, lastWorker: null, endedAt: ended })).toBeNull();
        });
    });
});

describe("a kind's icon", () => {
    it("is the kind's own, where it has one, and tells kinds of one family apart", () => {
        const [generate, edit] = [kindIcon("image.generate"), kindIcon("image.edit")];
        expect(generate.name).not.toBe(edit.name);
        expect([generate.family, edit.family]).toEqual(["image", "image"]);
        expect(kindIcon("mesh.reconstruct").name).not.toBe(kindIcon("mesh.generate").name);
    });

    it("is its family's for a new kind of a known family, coloured as the family", () => {
        expect(kindIcon("image.upscale")).toEqual({ name: kindIcon("image.something-else").name, family: "image" });
        expect(kindIcon("image.upscale").name).not.toBe(kindIcon("mesh.upscale").name);
    });

    it("is the plain one, of no family, for a kind of no known family, even one named like a property of an object", () => {
        const plain = kindIcon("test.echo");
        expect(plain.family).toBeNull();
        for (const kind of ["toString", "constructor.name", "__proto__.x"]) expect(kindIcon(kind)).toEqual(plain);
    });
});

describe("times and sizes", () => {
    const now = Date.UTC(2026, 11, 4, 12, 0, 0);
    const before = (seconds: number) => new Date(now - seconds * 1000).toISOString();
    const unit = (said: string) => said.replace(/[\d.]+/g, "");

    it("says how long ago, and how far ahead", () => {
        expect([0, 2, 4].map((seconds) => ago(before(seconds), now))).toEqual(Array(3).fill(ago(before(0), now)));
        expect(ago(before(2), now)).not.toContain("2");
        expect(ago(before(40), now)).toContain("40");
        expect(ago(before(-40), now)).toContain("40");
        expect(ago(before(-40), now)).not.toBe(ago(before(40), now));
        const counts: [number, number][] = [[12, 12], [300, 5], [3 * 3600, 3], [3 * 86400, 3]];
        for (const [seconds, count] of counts) expect([seconds, ago(before(seconds), now).includes(String(count))]).toEqual([seconds, true]);
        expect(new Set([12, 12 * 60, 12 * 3600, 3 * 86400].map((seconds) => unit(ago(before(seconds), now)))).size).toBe(4);
    });

    it("says how long", () => {
        expect(duration(850)).toContain("850");
        expect(duration(42_000)).toContain("42");
        expect(new Set([850, 42_000, 120_000, 7_200_000].map((milliseconds) => unit(duration(milliseconds)))).size).toBe(4);
        expect([duration(92_000).startsWith(duration(60_000)), duration(92_000).endsWith(duration(32_000))]).toEqual([true, true]);
        expect([duration(7_500_000).startsWith(duration(7_200_000)), duration(7_500_000).endsWith(duration(300_000))]).toEqual([true, true]);
        expect(duration(121_000).startsWith(duration(120_000))).toBe(true);
        expect(between(before(90), before(0), now)).toBe(duration(90_000));
        expect(between(before(30), null, now)).toBe(duration(30_000));
    });

    it("says when by the clock, with the day only where it isn't the day given", () => {
        const at = before(3600);
        const sameDay = timeOfDay(at, now);
        const otherDay = timeOfDay(at, now + 3 * 86_400_000);
        expect(otherDay).not.toBe(sameDay);
        expect(otherDay.endsWith(sameDay)).toBe(true);
        expect(timeOfDay(before(3601), now)).not.toBe(sameDay);
    });

    it("says how long roughly, to the minute from ten minutes on", () => {
        for (const milliseconds of [850, 42_000, 92_000, 599_000]) expect(roughDuration(milliseconds)).toBe(duration(milliseconds));
        expect(roughDuration(16 * 60_000 + 17_000)).toBe(duration(16 * 60_000));
        expect(roughDuration(16 * 60_000 + 31_000)).toBe(duration(17 * 60_000));
        expect(roughDuration(2 * 3_600_000 + 5 * 60_000 + 20_000)).toBe(duration(2 * 3_600_000 + 5 * 60_000));
    });

    it("says how big, in powers of 1000", () => {
        const counts: [number, string][] = [[512, "512"], [34_000, "34"], [2_400_000, "2.4"], [12_000_000_000, "12"]];
        for (const [value, count] of counts) expect([value, bytes(value).includes(count)]).toEqual([value, true]);
        expect(new Set([512, 34_000, 2_400_000, 12_000_000_000].map((value) => unit(bytes(value)))).size).toBe(4);
        expect([unit(bytes(999)), unit(bytes(1000))]).toEqual([unit(bytes(512)), unit(bytes(34_000))]);
    });

    it("says how much of a store is in use, in whole percent", () => {
        expect(share(30, 120)).toBe(25);
        expect(share(1, 3)).toBe(Math.round(100 / 3));
        expect(share(0, 120)).toBe(0);
        expect(share(120, 120)).toBe(100);
    });

    it("keeps a store's share in use between none and all, whatever it reports", () => {
        expect(share(150, 120)).toBe(share(120, 120));
        expect(share(-5, 120)).toBe(share(0, 120));
        expect([share(5, 0), share(0, 0), share(5, -1)]).toEqual([share(0, 120), share(0, 120), share(0, 120)]);
    });

    it("tells a store nearly full from one with room", () => {
        expect(share(nearlyFull, 100) >= nearlyFull).toBe(true);
        expect(share(nearlyFull - 1, 100) >= nearlyFull).toBe(false);
    });
});

describe("media", () => {
    /** Of a page with one packet, whose length is the header's last byte. */
    const oggPageHeaderSize = 28;

    it("knows a picture, a sound or a video by its first bytes", () => {
        const ascii = (text: string) => [...text].map((character) => character.charCodeAt(0));
        const riff = (form: string) => new Uint8Array([...ascii("RIFF"), 0, 0, 0, 0, ...ascii(form)]);
        const ogg = (codec: string) => new Uint8Array([...ascii("OggS"), ...ascii("\0".repeat(oggPageHeaderSize - 4)), ...ascii(codec)]).slice(0, mediaHeadSize);
        expect(mediaOf(new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a]))?.type).toBe("image/png");
        expect(mediaOf(new Uint8Array([0xff, 0xd8, 0xff, 0xe0]))?.type).toBe("image/jpeg");
        expect(mediaOf(new Uint8Array(ascii("GIF89a")))?.type).toBe("image/gif");
        expect(mediaOf(riff("WEBP"))).toMatchObject({ extension: "webp", shownAs: "picture" });
        expect(mediaOf(riff("WAVE"))).toMatchObject({ extension: "wav", shownAs: "sound" });
        expect(mediaOf(new Uint8Array([0, 0, 0, 0x20, ...ascii("ftypisom")]))).toMatchObject({ extension: "mp4", shownAs: "video" });
        expect(mediaOf(new Uint8Array(ascii("fLaC")))).toMatchObject({ extension: "flac", shownAs: "sound" });
        expect(mediaOf(new Uint8Array(ascii("ID3")))).toMatchObject({ extension: "mp3", shownAs: "sound" });
        expect(mediaOf(new Uint8Array([0xff, 0xfb, 0x90, 0x00]))).toMatchObject({ extension: "mp3", shownAs: "sound" });
        expect(mediaOf(ogg("OpusHead"))).toMatchObject({ extension: "opus", shownAs: "sound" });
        expect(mediaOf(ogg("\x01vorbis"))).toBeNull();
        expect(mediaOf(riff("AVI "))).toBeNull();
        expect(mediaOf(new Uint8Array(ascii('{"a": 1}')))).toBeNull();
    });
});
