// A peon's own page, in its frame on the dashboard (peon-frame.ts).

import type { PageRequest } from "@taiverns/shared";
import { useEffect, useRef, useState } from "preact/hooks";
import { api } from "../api";
import { useLoad } from "../hooks";
import { answerFrame, framedPage, textOf } from "../peon-frame";
import { ErrorNote, Loading } from "./ui";

/**
 * The page of a peon that answers for it, as the peon has it now. While the peon is `away` the page is hidden and asks
 * nothing, and once it is back the page is as it was left.
 */
export function PeonFrame({ poolId, peonId, name, away }: { poolId: string; peonId: string; name: string; away: boolean }) {
    const page = useLoad(async () => framedPage(textOf(await api.peonPage(poolId, peonId, { method: "GET", path: "" }))), [poolId, peonId]);
    const frame = useRef<HTMLIFrameElement>(null);
    const [height, setHeight] = useState<number | null>(null);
    const awayNow = useRef(away);
    awayNow.current = away;

    useEffect(() => {
        const ask = async (request: PageRequest) => {
            if (awayNow.current) throw new Error("The peon is offline.");
            return api.peonPage(poolId, peonId, request);
        };
        const host = { ask, confirm: (question: string) => window.confirm(question), resize: setHeight };
        const heard = async (event: MessageEvent) => {
            const source = frame.current?.contentWindow ?? null;
            if (source === null || event.source !== source) return;
            const answer = await answerFrame(event.data, host);
            // The frame has no origin to name; what it is told is its own peon's answer.
            if (answer !== null) source.postMessage(answer, "*");
        };
        window.addEventListener("message", heard);
        return () => window.removeEventListener("message", heard);
    }, [poolId, peonId]);

    if (page.data === null) {
        if (away) return null;
        return page.error === null ? <Loading label="Opening the peon's page…" /> : (
            <>
                <ErrorNote error={page.error}>The peon's page didn't open: {page.error.message}</ErrorNote>
                <button type="button" class="button" onClick={() => void page.refresh()}>
                    Try again
                </button>
            </>
        );
    }
    return <iframe ref={frame} class="peon-frame" title={`The page of ${name}`} sandbox="allow-scripts" srcdoc={page.data} hidden={away} style={height === null ? undefined : { height: `${height}px` }} />;
}
