// What the server says when it sends the browser back from a sign-in to OneDrive or Google Drive.

import { describe, expect, it } from "vitest";
import { storeOutcome } from "../src/account-stores";

describe("a sign-in's outcome", () => {
    it("is read from the address's query, before the page's # address", () => {
        const message = "The provider didn't sign the tAIvern in: The user declined.";
        expect(storeOutcome("?store=connected")).toEqual({ connected: true });
        expect(storeOutcome(`?${new URLSearchParams({ storeError: message })}`)).toEqual({ connected: false, message });
        expect(storeOutcome("")).toBeNull();
        expect(storeOutcome("?other=1")).toBeNull();
    });
});
