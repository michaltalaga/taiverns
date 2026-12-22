// The dashboard's pages, in the part of the address after #, so that the Cloudflare Worker serves one page for all of
// them. Addresses use the API's plain words (CONTEXT.md, decision 17); the pages themselves use the theme's.

import type { Me } from "@taiverns/shared";
import { useEffect, useState } from "preact/hooks";
import type { StatsDimension, StatsFilter } from "./stats";

export type PoolTab = "board" | "workers" | "models" | "jobs" | "stats" | "members" | "storage" | "settings";

export type Route =
    | { page: "home" }
    /** `only`: on the Stats tab, what it is narrowed to, such as one peon; nothing for all of it. */
    | { page: "pool"; poolId: string; tab: PoolTab; only?: StatsFilter }
    | { page: "job"; poolId: string; jobId: string }
    /** A peon's own page, for its user to control it. */
    | { page: "peon"; poolId: string; peonId: string }
    | { page: "keys" }
    | { page: "account" }
    | { page: "accounts" }
    | { page: "pair" }
    | { page: "join"; code: string }
    | { page: "notFound" };

const tabs: readonly PoolTab[] = ["board", "workers", "models", "jobs", "stats", "members", "storage", "settings"];

/** The words a Stats tab's address narrows it by, as `#/pools/{pool}/stats/worker/{id}/kind/{kind}`: the API's plain words. */
const statsWords: Readonly<Record<StatsDimension, string>> = { kind: "kind", model: "model", worker: "worker", keyId: "client" };

/** What the rest of a Stats tab's address narrows it to: pairs of a word and a value, each word once; null for an address that isn't one. */
function parseStatsFilter(parts: readonly string[]): StatsFilter | null {
    const only: StatsFilter = {};
    for (let index = 0; index < parts.length; index += 2) {
        const dimension = (Object.keys(statsWords) as StatsDimension[]).find((each) => statsWords[each] === parts[index]);
        const value = parts[index + 1];
        if (dimension === undefined || value === undefined || only[dimension] !== undefined) return null;
        only[dimension] = value;
    }
    return only;
}

function statsPath(only: StatsFilter): string {
    return (Object.keys(statsWords) as StatsDimension[]).flatMap((dimension) => (only[dimension] === undefined ? [] : [`/${statsWords[dimension]}/${encodeURIComponent(only[dimension])}`])).join("");
}

export function parseRoute(hash: string): Route {
    const parts = hash.replace(/^#\/?/, "").split("/").filter((part) => part !== "").map(decodeURIComponent);
    const [first, id, second, third, ...rest] = parts;
    if (first === undefined) return { page: "home" };
    if (first === "keys" && id === undefined) return { page: "keys" };
    if (first === "account" && id === undefined) return { page: "account" };
    if (first === "accounts" && id === undefined) return { page: "accounts" };
    if (first === "pair" && id === undefined) return { page: "pair" };
    if (first === "join" && id !== undefined && second === undefined) return { page: "join", code: id };
    if (first === "pools" && id !== undefined && second === "stats" && third !== undefined) {
        const only = parseStatsFilter([third, ...rest]);
        return only === null ? { page: "notFound" } : { page: "pool", poolId: id, tab: "stats", only };
    }
    if (first === "pools" && id !== undefined && rest.length === 0) {
        if (second === undefined) return { page: "pool", poolId: id, tab: "board" };
        if (second === "jobs" && third !== undefined) return { page: "job", poolId: id, jobId: third };
        if (second === "workers" && third !== undefined) return { page: "peon", poolId: id, peonId: third };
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
            if (route.tab === "board") return `#/pools/${encodeURIComponent(route.poolId)}`;
            return `#/pools/${encodeURIComponent(route.poolId)}/${route.tab}${route.tab === "stats" && route.only !== undefined ? statsPath(route.only) : ""}`;
        case "job":
            return `#/pools/${encodeURIComponent(route.poolId)}/jobs/${encodeURIComponent(route.jobId)}`;
        case "peon":
            return `#/pools/${encodeURIComponent(route.poolId)}/workers/${encodeURIComponent(route.peonId)}`;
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

/** A peon's stats: its tAIvern's Stats tab, narrowed to it. */
export function peonStats(poolId: string, peonId: string): string {
    return href({ page: "pool", poolId, tab: "stats", only: { worker: peonId } });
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
