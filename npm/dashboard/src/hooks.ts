// Loading what a page shows, and keeping it fresh while the page is in view.

import { useCallback, useEffect, useRef, useState } from "preact/hooks";

export interface Loaded<T> {
    /** The last answer; kept while a refresh fails, so the page doesn't go blank. */
    data: T | null;
    /** The last refresh's failure, cleared by the next success. */
    error: Error | null;
    /** When `data` last came, in milliseconds since the epoch. */
    at: number | null;
    /** Loads again now. */
    refresh: () => Promise<void>;
}

/**
 * Loads `load()` and, with an interval, again every `intervalMs` while the page is visible. `keys` say when to start
 * over (another tAIvern, another quest). Answers that come back after the keys changed are dropped.
 */
export function useLoad<T>(load: () => Promise<T>, keys: readonly unknown[], intervalMs: number | null = null): Loaded<T> {
    const [data, setData] = useState<T | null>(null);
    const [error, setError] = useState<Error | null>(null);
    const [at, setAt] = useState<number | null>(null);
    const generation = useRef(0);
    const loadRef = useRef(load);
    loadRef.current = load;

    const refresh = useCallback(async () => {
        const mine = generation.current;
        try {
            const value = await loadRef.current();
            if (mine !== generation.current) return;
            setData(value);
            setError(null);
            setAt(Date.now());
        } catch (failure) {
            if (mine !== generation.current) return;
            setError(failure instanceof Error ? failure : new Error(String(failure)));
        }
    }, []);

    useEffect(() => {
        generation.current++;
        setData(null);
        setError(null);
        setAt(null);
        void refresh();
        if (intervalMs === null) return;
        const timer = window.setInterval(() => {
            if (document.visibilityState === "visible") void refresh();
        }, intervalMs);
        const visible = () => {
            if (document.visibilityState === "visible") void refresh();
        };
        document.addEventListener("visibilitychange", visible);
        return () => {
            window.clearInterval(timer);
            document.removeEventListener("visibilitychange", visible);
        };
    }, keys);

    return { data, error, at, refresh };
}

/** The time now, ticking every second, so that "12 s ago" stays true. */
export function useNow(): number {
    const [now, setNow] = useState(() => Date.now());
    useEffect(() => {
        const timer = window.setInterval(() => setNow(Date.now()), 1000);
        return () => window.clearInterval(timer);
    }, []);
    return now;
}

/** Runs an action from a button: tracks that it is under way, and what went wrong. */
export function useAction<A extends unknown[]>(action: (...args: A) => Promise<unknown>): { run: (...args: A) => Promise<boolean>; busy: boolean; error: Error | null; clear: () => void } {
    const [busy, setBusy] = useState(false);
    const [error, setError] = useState<Error | null>(null);
    const run = async (...args: A) => {
        setBusy(true);
        setError(null);
        try {
            await action(...args);
            return true;
        } catch (failure) {
            setError(failure instanceof Error ? failure : new Error(String(failure)));
            return false;
        } finally {
            setBusy(false);
        }
    };
    return { run, busy, error, clear: () => setError(null) };
}
