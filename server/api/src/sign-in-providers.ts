// Signing a user in to the dashboard with an account at Google, Microsoft or GitHub (CONTEXT.md, decision 67): the
// provider vouches for the account's emails, and the user whose email is one of them is signed in (directory.ts). Google's
// and Microsoft's apps are the server's for Google Drive and OneDrive, with another redirect URI each; GitHub's is an app
// of its own. Signing in is OAuth's authorization code (oauth.ts); what each provider adds is how it vouches for an
// email. Another provider is one SignInService.

import { type SignInProvider, signInProviderNames, signInProviders } from "@taiverns/shared";
import { AccountApi } from "./account-api";
import type { Env } from "./env";
import { BoardError } from "./errors";
import { googleClient } from "./google-drive-store";
import { authorizeUrl, type OAuthApp, redeem, registered, type Tokens } from "./oauth";
import { microsoftClient } from "./onedrive-store";
import type { FetchLike } from "./s3-store";

const defaultGitHubLogin = "https://github.com/login/oauth";
const defaultGitHubApi = "https://api.github.com";

/** A provider users sign in with. */
export interface SignInService {
    /** The provider's name, for what a person reads. */
    name: string;
    /** The server's app registered with the provider; null when none is, and the server signs nobody in there. */
    app: OAuthApp | null;
    /** The emails of the account signed in to that the provider has verified, its main one first. */
    verifiedEmails(tokens: Tokens, app: OAuthApp, fetch: FetchLike): Promise<string[]>;
}

/** How the server signs users in with providers: their apps, from the Cloudflare Worker's secrets, and the network. */
export class SignInProviders {
    private readonly services: Record<SignInProvider, SignInService>;

    constructor(env: Env, private readonly fetch: FetchLike, private readonly now: () => number) {
        this.services = { google: google(env), microsoft: microsoft(env), github: gitHub(env) };
    }

    /** The providers the server has an app with. */
    offered(): SignInProvider[] {
        return signInProviders.filter((provider) => this.services[provider].app !== null);
    }

    name(provider: SignInProvider): string {
        return this.services[provider].name;
    }

    /** Refuses a provider the server has no app with, as `notFound`. */
    ensureOffered(provider: SignInProvider): void {
        this.app(provider);
    }

    /** Where to send the browser to sign in. `notFound` when the server has no app with the provider. */
    authorizeUrl(provider: SignInProvider, redirectUri: string, state: string): string {
        return authorizeUrl(this.app(provider), redirectUri, state);
    }

    /** Redeems the code the provider sent the browser back with, for the emails of the account it signed in to that it has verified. */
    async verifiedEmails(provider: SignInProvider, code: string, redirectUri: string): Promise<string[]> {
        const app = this.app(provider);
        const tokens = await redeem(app, code, redirectUri, this.fetch, this.now(), "sign you in");
        return (await this.services[provider].verifiedEmails(tokens, app, this.fetch)).map((email) => email.trim().toLowerCase());
    }

    private app(provider: SignInProvider): OAuthApp {
        const service = this.services[provider];
        if (service.app === null) throw new BoardError("notFound", `This server signs nobody in with ${service.name}: no app of its own is registered there. Its admin registers one, and sets its id and secret as the Cloudflare Worker's secrets (DESIGN.md, "Running a server").`);
        return service.app;
    }
}

/** Google, with the app the server has for Google Drive. Its identity token says whether Google verified the email. */
function google(env: Env): SignInService {
    const client = googleClient(env);
    return {
        name: signInProviderNames.google,
        app: client === null ? null : { ...client, provider: "Google", scopes: ["openid", "email"], authorizeParameters: { prompt: "select_account" } },
        async verifiedEmails(tokens, app) {
            const claims = identity(tokens, app);
            const verified = claims?.email_verified === true || claims?.email_verified === "true";
            return verified && typeof claims.email === "string" ? [claims.email] : [];
        },
    };
}

/**
 * Microsoft, personal accounts and work ones, with the app the server has for OneDrive. Its identity token carries the
 * email only where Microsoft knows who owns its domain, as it does for an app made since June 2023 unless the app
 * turned that off (removeUnverifiedEmailClaim); `xms_edov`, where the app asks for it, says so too.
 */
function microsoft(env: Env): SignInService {
    const client = microsoftClient(env);
    return {
        name: signInProviderNames.microsoft,
        app: client === null ? null : { ...client, provider: "Microsoft", scopes: ["openid", "email"], authorizeParameters: { response_mode: "query", prompt: "select_account" } },
        async verifiedEmails(tokens, app) {
            const claims = identity(tokens, app);
            const unverified = claims?.xms_edov === false || claims?.xms_edov === "false";
            return !unverified && typeof claims?.email === "string" ? [claims.email] : [];
        },
    };
}

/** GitHub, with an app of its own (GITHUB_CLIENT_ID and GITHUB_CLIENT_SECRET). It isn't OpenID Connect: its API lists the account's emails, each with whether GitHub verified it. */
function gitHub(env: Env): SignInService {
    const login = env.GITHUB_LOGIN_URL ?? defaultGitHubLogin;
    const api = env.GITHUB_API_URL ?? defaultGitHubApi;
    const app = registered(env.GITHUB_CLIENT_ID, env.GITHUB_CLIENT_SECRET);
    return {
        name: signInProviderNames.github,
        app: app === null ? null : { ...app, provider: "GitHub", authorizeUrl: `${login}/authorize`, tokenUrl: `${login}/access_token`, scopes: ["user:email"], authorizeParameters: { prompt: "select_account" } },
        async verifiedEmails(tokens, _app, fetch) {
            const headers = { Accept: "application/vnd.github+json", "User-Agent": "taiverns", "X-GitHub-Api-Version": "2022-11-28" };
            const emails = await new AccountApi("GitHub", fetch, tokens.accessToken).json<{ email: string; primary: boolean; verified: boolean }[]>(`${api}/user/emails`, { headers }, "read your account's emails");
            return emails.filter((email) => email.verified).sort((a, b) => Number(b.primary) - Number(a.primary)).map((email) => email.email);
        },
    };
}

/** The identity token's claims, if it is for the server's app. */
function identity(tokens: Tokens, app: OAuthApp): Record<string, unknown> | null {
    return tokens.claims !== null && tokens.claims.aud === app.clientId ? tokens.claims : null;
}
