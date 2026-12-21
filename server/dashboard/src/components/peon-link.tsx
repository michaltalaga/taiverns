// A peon's name, wherever the dashboard shows one, opening its stats: its tAIvern's Stats tab, narrowed to it.

import type { ComponentChildren } from "preact";
import { peonStats } from "../router";

/** The peon's name, as a link to its stats. */
export function PeonLink({ poolId, peonId, children }: { poolId: string; peonId: string; children: ComponentChildren }) {
    return (
        <a class="peon-link" href={peonStats(poolId, peonId)} title="This peon's stats">
            {children}
        </a>
    );
}

/**
 * The peon's name inside something that is a link already, such as a quest's row, which can't hold another: it opens the
 * peon's stats in place of the row's own page, or in a new tab with Ctrl or ⌘ held, as a link would.
 */
export function NestedPeonLink({ poolId, peonId, class: className, title, children }: { poolId: string; peonId: string; class: string; title: string; children: ComponentChildren }) {
    const address = peonStats(poolId, peonId);
    const open = (event: MouseEvent | KeyboardEvent) => {
        event.preventDefault();
        event.stopPropagation();
        if (event.ctrlKey || event.metaKey) window.open(address, "_blank");
        else window.location.hash = address;
    };
    return (
        <span
            class={`${className} peon-link`}
            role="link"
            tabIndex={0}
            title={title}
            data-href={address}
            onClick={open}
            onKeyDown={(event) => {
                if (event.key === "Enter") open(event);
            }}
        >
            {children}
        </span>
    );
}
