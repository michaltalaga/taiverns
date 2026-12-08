// The dashboard's frame: who is signed in, the bar at the top, and the page the address names.

import type { Me } from "@taiverns/shared";
import { useEffect, useState } from "preact/hooks";
import { api, ApiError } from "./api";
import { Chip, Empty, Loading, NotFound } from "./components/ui";
import { MeContext } from "./context";
import { AccountsPage } from "./pages/accounts";
import { Home } from "./pages/home";
import { JobPage } from "./pages/job";
import { KeysPage } from "./pages/keys";
import { JoinLinkPage, PairPage } from "./pages/peons";
import { PoolPage } from "./pages/pool";
import { Logo, SignIn } from "./pages/sign-in";
import { href, opens, type Route, shown, useRoute } from "./router";
import { session } from "./session";
import { accountRoles, roles } from "./words";

type Who = { state: "signedOut"; refusal: string | null } | { state: "checking" } | { state: "known"; me: Me } | { state: "unreachable"; message: string };

export function App() {
    const route = useRoute();
    const [who, setWho] = useState<Who>(session.signedIn ? { state: "checking" } : { state: "signedOut", refusal: null });

    const check = async () => {
        if (!session.signedIn) {
            setWho({ state: "signedOut", refusal: null });
            return;
        }
        try {
            setWho({ state: "known", me: await api.me() });
        } catch (error) {
            if (error instanceof ApiError && error.status === 401) {
                session.signOut();
                setWho({ state: "signedOut", refusal: "The server doesn't know that key, or it was revoked, or its user was deleted." });
            } else {
                setWho({ state: "unreachable", message: error instanceof Error ? error.message : String(error) });
            }
        }
    };

    useEffect(() => {
        void check();
        return session.onChange(() => {
            setWho(session.signedIn ? { state: "checking" } : { state: "signedOut", refusal: null });
            void check();
        });
    }, []);

    // A join link opened in a browser says what to run on the machine, to anyone, signed in or not.
    if (route.page === "join") return <JoinLinkPage code={route.code} />;
    if (who.state === "signedOut") return <SignIn refusal={who.refusal} />;
    if (who.state === "checking") return <Loading label="Opening the dashboard…" />;
    if (who.state === "unreachable") {
        return (
            <main class="page">
                <Empty title="The server can't be reached.">
                    <p>{who.message}</p>
                    <button type="button" class="button" onClick={() => void check()}>
                        Try again
                    </button>
                </Empty>
            </main>
        );
    }
    const refreshMe = async () => {
        setWho({ state: "known", me: await api.me() });
    };
    const page = shown(who.me, route);
    return (
        <MeContext.Provider value={who.me}>
            <TopBar me={who.me} route={page} />
            <Page route={page} onPoolsChanged={refreshMe} />
        </MeContext.Provider>
    );
}

function TopBar({ me, route }: { me: Me; route: Route }) {
    const current = (page: Route["page"]) => (route.page === page ? "page" : undefined);
    return (
        <header class="top-bar">
            <a class="top-home" href="#/" aria-label="tAIverns: your tAIverns">
                <Logo />
            </a>
            <nav class="top-nav" aria-label="Dashboard">
                <a href="#/" aria-current={route.page === "home" || route.page === "pool" || route.page === "job" ? "page" : undefined}>
                    tAIverns
                </a>
                {me.account !== null && (
                    <a href={href({ page: "keys" })} aria-current={current("keys")}>
                        Keys
                    </a>
                )}
                {opens(me, { page: "accounts" }) && (
                    <a href={href({ page: "accounts" })} aria-current={current("accounts")}>
                        Users
                    </a>
                )}
            </nav>
            <div class="top-who">
                <span class="top-name" title={me.account === null ? roles[me.role].label : `${accountRoles[me.account.role].label}, with an ${roles[me.role].label.toLowerCase()}`}>
                    {me.account?.name ?? "Admin key"}
                </span>
                {me.account !== null && me.admin && <Chip tone="good">Admin</Chip>}
                <button type="button" class="button button-small" onClick={() => session.signOut()}>
                    Sign out
                </button>
            </div>
        </header>
    );
}

function Page({ route, onPoolsChanged }: { route: Route; onPoolsChanged: () => Promise<void> }) {
    switch (route.page) {
        case "home":
            return <Home onPoolsChanged={onPoolsChanged} />;
        case "pool":
            return <PoolPage poolId={route.poolId} tab={route.tab} />;
        case "job":
            return <JobPage poolId={route.poolId} jobId={route.jobId} />;
        case "keys":
            return <KeysPage />;
        case "accounts":
            return <AccountsPage />;
        case "pair":
            return <PairPage />;
        case "join":
            return <JoinLinkPage code={route.code} />;
        case "notFound":
            return <NotFound />;
    }
}
