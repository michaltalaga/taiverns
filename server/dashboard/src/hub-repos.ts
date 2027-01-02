// The repositories a tAIvern's models came from, read from the hub as they are now, each once while the page is open, and
// when a commit of one was made: what the Models tab needs to say what a model is, and what it could be updated to.

import { useEffect, useRef, useState } from "preact/hooks";
import { type Fetcher, type HubModel, readModel } from "./hub";
import type { HubPlace } from "./model-updates";

const currentRevision = "main";

/** Reads each of some things once, by their keys, as they are first asked for; gives those that have come, or why one didn't. */
function useReads<T>(keys: readonly string[], read: (key: string) => Promise<T>): ReadonlyMap<string, T | Error> {
    const asked = useRef(new Set<string>());
    const [come, setCome] = useState<ReadonlyMap<string, T | Error>>(new Map());
    useEffect(() => {
        for (const key of keys) {
            if (asked.current.has(key)) continue;
            asked.current.add(key);
            void read(key)
                .catch((error: unknown) => (error instanceof Error ? error : new Error(String(error))))
                .then((answer) => setCome((current) => new Map(current).set(key, answer)));
        }
    }, [keys.join(" ")]);
    return come;
}

/** Each repository as it is now, or why it couldn't be read; one not in the answer is still being read. */
export function useRepos(fetcher: Fetcher, repos: readonly string[]): ReadonlyMap<string, HubModel | Error> {
    return useReads(repos, (repo) => readModel(fetcher, repo, currentRevision, null));
}

/** A commit of a repository, as the dates of `useCommitDates` are kept by. */
export const commitKey = ({ repo, commit }: Pick<HubPlace, "repo" | "commit">) => `${repo}@${commit}`;

/** When the commits that some files were taken at were made, by `commitKey`; those of the repositories already read, `known`, aren't asked for again. One the hub doesn't say isn't in the answer. */
export function useCommitDates(fetcher: Fetcher, places: readonly HubPlace[], known: readonly HubModel[]): ReadonlyMap<string, string> {
    const dates = new Map(known.flatMap((model) => (model.updatedAt === null ? [] : [[commitKey(model), model.updatedAt] as const])));
    const reads = useReads([...new Set(places.map(commitKey))].filter((key) => !dates.has(key)), async (key) => {
        const at = key.lastIndexOf("@");
        return (await readModel(fetcher, key.slice(0, at), key.slice(at + 1), null)).updatedAt;
    });
    for (const [key, date] of reads) if (typeof date === "string") dates.set(key, date);
    return dates;
}
