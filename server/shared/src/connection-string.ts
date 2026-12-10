// A quest giver's connection string: the one value a project needs to post to a tAIvern, a URL with the key as its user,
// https://<key>@taiverns.example/pools/<pool> (CONTEXT.md, decision 47). The dashboard makes it, and @taiverns/client
// reads it, both with this code; Taiverns.Client reads it with the same rules (ConnectionString.cs).
//
// The rules are strict, so that both clients take exactly the same strings: http or https; a key and a pool of URL
// characters that need no escaping; a host name, an IPv4 address or an IPv6 one in brackets, and a port; and the path
// /pools/<pool>, with nothing after it. Spaces, tabs and line ends around it are dropped. Nothing else is read, and an
// error never repeats the string, since it holds the key.

/** The environment variable both clients read their connection string from when they are given none. */
export const connectionStringVariable = "TAIVERNS_URL";

/** What a connection string names: the server, by its origin ("https://taiverns.example"), the pool, and the key. */
export interface Connection {
    server: string;
    pool: string;
    key: string;
}

const label = "[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?";
const pattern = new RegExp(`^(https?)://([A-Za-z0-9._~-]+)@((?:${label})(?:\\.${label})*|\\[[0-9A-Fa-f:.]+\\])(?::([0-9]{1,5}))?/pools/([A-Za-z0-9_~-][A-Za-z0-9._~-]*)/?$`);
const around = /^[ \t\r\n]+|[ \t\r\n]+$/g;

/** What a connection string looks like, for errors. */
export const connectionStringShape = "https://<key>@<server>/pools/<tAIvern id>";

/** Reads a connection string, or throws an error that says what is wrong with it, without repeating it. */
export function parseConnectionString(text: string): Connection {
    const trimmed = text.replace(around, "");
    const match = pattern.exec(trimmed);
    if (match === null) throw refusal(problem(trimmed));
    const [, scheme, key, host, port, pool] = match as unknown as [string, string, string, string, string | undefined, string];
    const number = port === undefined ? null : Number(port);
    if (number === 0 || (number !== null && number > 65535)) throw refusal("has a port that doesn't exist, which is 1 to 65535");
    const defaultPort = scheme === "https" ? 443 : 80;
    return { server: `${scheme}://${host.toLowerCase()}${number === null || number === defaultPort ? "" : `:${number}`}`, pool, key };
}

/** The connection string of a pool on a server, by its origin, for a key. It throws if they make no string that `parseConnectionString` reads back. */
export function connectionString(server: string, pool: string, key: string): string {
    const origin = /^(https?:\/\/[^/@?#]+)\/?$/.exec(server);
    if (origin === null) throw new Error("A connection string's server is an origin, such as https://taiverns.example.");
    const [scheme, host] = origin[1]!.split("://") as [string, string];
    const text = `${scheme}://${key}@${host}/pools/${pool}`;
    parseConnectionString(text);
    return text;
}

function refusal(problem: string): Error {
    return new Error(`The connection string ${problem}. It is ${connectionStringShape}, as the dashboard gives it when it makes a quest giver key.`);
}

/** Why a string isn't a connection string, in a few words, never quoting it. */
function problem(text: string): string {
    if (text === "") return "is empty";
    const scheme = /^([A-Za-z][A-Za-z0-9+.-]*):\/\//.exec(text);
    if (scheme === null || (scheme[1] !== "https" && scheme[1] !== "http")) return "doesn't start with https:// (or http://)";
    const authority = text.slice(scheme[0].length).split(/[/?#]/, 1)[0]!;
    if (!authority.includes("@")) return "has no key: it goes before the server, followed by @";
    if (authority.slice(0, authority.lastIndexOf("@")).includes(":")) return "has a password, which it never has: the key alone goes before the @";
    if (!/^\/pools\/[^/?#]+\/?$/.test(text.slice(scheme[0].length + authority.length))) return "doesn't end in /pools/<tAIvern id>, with nothing after it";
    return "has a key, a server or a tAIvern id with a character it can't have";
}
