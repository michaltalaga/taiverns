// Who is using the dashboard: the password a user signed in with, which is one of their account keys (CONTEXT.md,
// decision 45), or the account key a sign-in with a provider gave this browser (decision 67), kept by this browser.
// Everything else asks this module for the Authorization header.

const storageKey = "taiverns.key";
/** The key a sign-in with a provider gave this browser: its own, which it revokes as it signs out. */
const ownKeyStorageKey = "taiverns.ownKey";

/** An account key this browser was given, by its account and its id. */
export interface OwnKey {
    accountId: string;
    keyId: string;
}

type Listener = () => void;

export class Session {
    private readonly listeners = new Set<Listener>();

    constructor(private readonly storage: Pick<Storage, "getItem" | "setItem" | "removeItem">) {}

    /** The header the API calls carry; null while nobody is signed in. */
    authorization(): string | null {
        const key = this.storage.getItem(storageKey);
        return key === null ? null : `Bearer ${key}`;
    }

    get signedIn(): boolean {
        return this.storage.getItem(storageKey) !== null;
    }

    /** `own`: the key was given to this browser by a sign-in with a provider, and is its own to revoke; null for a password, which is the user's. */
    signInWithKey(key: string, own: OwnKey | null = null): void {
        this.storage.setItem(storageKey, key.trim());
        if (own === null) this.storage.removeItem(ownKeyStorageKey);
        else this.storage.setItem(ownKeyStorageKey, JSON.stringify(own));
        this.changed();
    }

    /** The key a sign-in with a provider gave this browser, which it revokes as it signs out; null for a password. */
    ownKey(): OwnKey | null {
        const kept = this.storage.getItem(ownKeyStorageKey);
        if (kept === null) return null;
        try {
            const own = JSON.parse(kept) as Partial<OwnKey>;
            return typeof own.accountId === "string" && typeof own.keyId === "string" ? { accountId: own.accountId, keyId: own.keyId } : null;
        } catch {
            return null;
        }
    }

    signOut(): void {
        this.storage.removeItem(storageKey);
        this.storage.removeItem(ownKeyStorageKey);
        this.changed();
    }

    onChange(listener: Listener): () => void {
        this.listeners.add(listener);
        return () => this.listeners.delete(listener);
    }

    private changed(): void {
        for (const listener of this.listeners) listener();
    }
}

export const session = new Session(window.localStorage);
