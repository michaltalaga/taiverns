// The dashboard's pages, in the part of the address after #, so that the Cloudflare Worker serves one page for all of
// them. Addresses use the API's plain words (CONTEXT.md, decision 17); the pages themselves use the theme's.

import type { Me } from "@taiverns/shared";
import { useEffect, useState } from "preact/hooks";

export type PoolTab = "board" | "workers" | "models" | "jobs" | "stats" | "members" | "storage" | "settings";

export type Route =
    | { page: "home" }
    | { page: "pool"; poolId: string; tab: PoolTab }
    | { page: "job"; poolId: string; jobId: string }
    | { page: "keys" }
    | { page: "account" }
    | { page: "accounts" }
    | { page: "pair" }
    | { page: "join"; code: string }
    | { page: "notFound" };

const tabs: readonly PoolTab[] = ["board", "workers", "models", "jobs", "stats", "members", "storage", "settings"];

export function parseRoute(hash: string): Route {
    const parts = hash.replace(/^#\/?/, "").split("/").filter((part) => part !== "").map(decodeURIComponent);
    const [first, id, second, third, ...rest] = parts;
    if (first === undefined) return { page: "home" };
    if (first === "keys" && id === undefined) return { page: "keys" };
    if (first === "account" && id === undefined) return { page: "account" };
    if (first === "accounts" && id === undefined) return { page: "accounts" };
    if (first === "pair" && id === undefined) return { page: "pair" };
    if (first === "join" && id !== undefined && second === undefined) return { page: "join", code: id };
    if (first === "pools" && id !== undefined && rest.length === 0) {
        if (second === undefined) return { page: "pool", poolId: id, tab: "board" };
        if (second === "jobs" && third !== undefined) return { page: "job", poolId: id, jobId: third };
        if (third === undefined && (tabs as readonly string[]).includes(second)) return { page: "pool", poolId: id, tab: second as PoolTab };
    }
    return { page: "notFound" };
}

export function href(route: Route): string {
    switch (route.page) {
        case "home":
        case "notFound":
            return "#/";
        case "pool":
            return route.tab === "board" ? `#/pools/${encodeURIComponent(route.poolId)}` : `#/pools/${encodeURIComponent(route.poolId)}/${route.tab}`;
        case "job":
            return `#/pools/${encodeURIComponent(route.poolId)}/jobs/${encodeURIComponent(route.jobId)}`;
        case "keys":
            return "#/keys";
        case "account":
            return "#/account";
        case "accounts":
            return "#/accounts";
        case "pair":
            return "#/pair";
        case "join":
            return `#/join/${encodeURIComponent(route.code)}`;
    }
}

/** The pages only an admin opens. */
const adminPages: readonly Route["page"][] = ["accounts"];

/** Whether the signed-in key opens a page. The server refuses the rest anyway; the dashboard doesn't show them. */
export function opens(me: Me, route: Route): boolean {
    return me.admin || !adminPages.includes(route.page);
}

/**
 * The page to show for an address. A page the key doesn't open is no page at all to it, as if the address were
 * mistyped: what isn't someone's to see is hidden, not explained.
 */
export function shown(me: Me, route: Route): Route {
    return opens(me, route) ? route : { page: "notFound" };
}

export function useRoute(): Route {
    const [route, setRoute] = useState(() => parseRoute(window.location.hash));
    useEffect(() => {
        const changed = () => {
            setRoute(parseRoute(window.location.hash));
            window.scrollTo(0, 0);
        };
        window.addEventListener("hashchange", changed);
        return () => window.removeEventListener("hashchange", changed);
    }, []);
    return route;
}
