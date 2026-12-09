import { abortAllDurableObjects, reset } from "cloudflare:test";
import { afterEach, beforeEach, vi } from "vitest";
import { forgetStores, setUpServer } from "./helpers";

// Each test starts on a server set up by its first admin, whose key is helpers' adminKey.
beforeEach(setUpServer);

afterEach(async () => {
    vi.restoreAllMocks();
    forgetStores();
    await reset();
    await abortAllDurableObjects();
});
