// The dashboard's frame: who is signed in, the bar at the top, and the page the address names.

import type { Me } from "@taiverns/shared";
import { useEffect, useState } from "preact/hooks";
import { api, ApiError } from "./api";
import { Chip, Empty, Loading, NotFound } from "./components/ui";
import { MeContext } from "./context";
import { AccountPage } from "./pages/account";
import { AccountsPage } from "./pages/accounts";
import { Home } from "./pages/home";
import { JobPage } from "./pages/job";
import { KeysPage } from "./pages/keys";
import { Landing } from "./pages/landing";
import { JoinLinkPage, PairPage } from "./pages/peons";
import { PeonPage } from "./pages/peon";
import { PoolPage } from "./pages/pool";
import { Logo } from "./pages/sign-in";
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
                setWho({ state: "signedOut", refusal: "You were signed out: your password or sign-in was revoked, or your user was deleted. Sign in again." });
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
    if (who.state === "signedOut") return <Landing refusal={who.refusal} />;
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
            <Page route={page} onMeChanged={refreshMe} />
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
                <a href="#/" aria-current={route.page === "home" || route.page === "pool" || route.page === "job" || route.page === "peon" ? "page" : undefined}>
                    tAIverns
                </a>
                <a href={href({ page: "keys" })} aria-current={current("keys")}>
                    Keys
                </a>
                {opens(me, { page: "accounts" }) && (
                    <a href={href({ page: "accounts" })} aria-current={current("accounts")}>
                        Users
                    </a>
                )}
            </nav>
            <div class="top-who">
                <a class="top-name" href={href({ page: "account" })} aria-current={current("account")} title={`${me.account.email ?? me.account.name}: ${accountRoles[me.account.role].label.toLowerCase()}, with an ${roles[me.role].label.toLowerCase()}. Your account`}>
                    {me.account.name}
                </a>
                {me.admin && <Chip tone="good">Admin</Chip>}
                <button type="button" class="button button-small" onClick={() => void signOut()}>
                    Sign out
                </button>
            </div>
        </header>
    );
}

/** Signs out, revoking the key a sign-in with a provider gave this browser; a password is the user's, and stays. */
async function signOut(): Promise<void> {
    const own = session.ownKey();
    // Revoking it is refused while it is the last admin's last account key, which then stays on their Keys page.
    if (own !== null) await api.revokeKey(own.accountId, own.keyId).catch(() => undefined);
    session.signOut();
}

/** `onMeChanged` reads who is signed in again, once their tAIverns or their account changed. */
function Page({ route, onMeChanged }: { route: Route; onMeChanged: () => Promise<void> }) {
    switch (route.page) {
        case "home":
            return <Home onPoolsChanged={onMeChanged} />;
        case "pool":
            return <PoolPage poolId={route.poolId} tab={route.tab} only={route.only} />;
        case "peon":
            return <PeonPage key={`${route.poolId}/${route.peonId}`} poolId={route.poolId} peonId={route.peonId} />;
        case "job":
            return <JobPage poolId={route.poolId} jobId={route.jobId} />;
        case "keys":
            return <KeysPage />;
        case "account":
            return <AccountPage onAccountChanged={onMeChanged} />;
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
