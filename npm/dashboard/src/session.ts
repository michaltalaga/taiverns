// Who is using the dashboard. Patrons will sign in one day (DESIGN.md, open questions); until then the patron pastes
// an account key, which this browser keeps. Signing in will replace what is kept here, not the calls that use it:
// everything else asks this module for the Authorization header.

const storageKey = "taiverns.key";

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

    signInWithKey(key: string): void {
        this.storage.setItem(storageKey, key.trim());
        this.changed();
    }

    signOut(): void {
        this.storage.removeItem(storageKey);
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
