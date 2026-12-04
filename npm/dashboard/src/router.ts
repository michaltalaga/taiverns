// The dashboard's pages, in the part of the address after #, so that the Cloudflare Worker serves one page for all of
// them. Addresses use the API's plain words (CONTEXT.md, decision 17); the pages themselves use the theme's.

import { useEffect, useState } from "preact/hooks";

export type PoolTab = "board" | "workers" | "models" | "jobs" | "members" | "storage";

export type Route =
    | { page: "home" }
    | { page: "pool"; poolId: string; tab: PoolTab }
    | { page: "job"; poolId: string; jobId: string }
    | { page: "keys" }
    | { page: "accounts" }
    | { page: "notFound" };

const tabs: readonly PoolTab[] = ["board", "workers", "models", "jobs", "members", "storage"];

export function parseRoute(hash: string): Route {
    const parts = hash.replace(/^#\/?/, "").split("/").filter((part) => part !== "").map(decodeURIComponent);
    const [first, id, second, third, ...rest] = parts;
    if (first === undefined) return { page: "home" };
    if (first === "keys" && id === undefined) return { page: "keys" };
    if (first === "accounts" && id === undefined) return { page: "accounts" };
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
        case "accounts":
            return "#/accounts";
    }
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
