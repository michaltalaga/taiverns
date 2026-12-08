import { abortAllDurableObjects, reset } from "cloudflare:test";
import { afterEach, vi } from "vitest";
import { forgetStores } from "./helpers";

afterEach(async () => {
    vi.restoreAllMocks();
    forgetStores();
    await reset();
    await abortAllDurableObjects();
});
