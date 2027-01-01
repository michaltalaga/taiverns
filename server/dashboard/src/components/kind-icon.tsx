// A quest's kind as a small line icon, 24 units square, in its family's colour (kind-icons.ts says which).

import type { JSX } from "preact";
import { kindIcon, type KindIconName } from "../kind-icons";
import { kindWords } from "../words";

/** A picture: its frame, at `x`, `y`, `size` units square, with hills in it. */
function Picture({ x = 3, y = 4, size = 16 }: { x?: number; y?: number; size?: number }) {
    const s = size / 16;
    return (
        <>
            <rect x={x} y={y} width={size + 2 * s} height={size} rx={2.5 * s} />
            <path d={`M${x} ${y + 12 * s}l${5 * s} ${-5 * s} ${5 * s} ${5 * s} ${2.5 * s} ${-2.5 * s} ${5.5 * s} ${4 * s}`} />
        </>
    );
}

/** A cube seen from above a corner, its top corner at `x`, `y`, `size` units across. */
function Cube({ x = 12, y = 3, size = 16 }: { x?: number; y?: number; size?: number }) {
    const h = size / 2;
    return <path d={`M${x} ${y}l${h} ${h / 2}v${h * 1.125}l${-h} ${h / 2}l${-h} ${-h / 2}v${-h * 1.125}z M${x - h} ${y + h / 2}l${h} ${h / 2} ${h} ${-h / 2} M${x} ${y + h}v${h * 1.125}`} />;
}

/** A four-pointed spark: something made anew. */
const spark = (x: number, y: number) => <path d={`M${x} ${y - 3}q.6 2.4 3 3q-2.4 .6 -3 3q-.6 -2.4 -3 -3q2.4 -.6 3 -3z`} />;

const drawings: Readonly<Record<KindIconName, () => JSX.Element>> = {
    image: () => (
        <>
            <Picture />
            <circle cx="15.5" cy="8.5" r="1.5" />
        </>
    ),
    "image.generate": () => (
        <>
            <Picture x={2} y={8} size={13} />
            {spark(18.5, 5.5)}
        </>
    ),
    "image.edit": () => (
        <>
            <Picture x={2} y={3} size={13} />
            <path d="M13 21.5l.8-3.3 6.2-6.2a1.75 1.75 0 0 1 2.5 2.5l-6.2 6.2z" />
        </>
    ),
    "image.matte": () => (
        <>
            <circle cx="6" cy="6.5" r="2.8" />
            <circle cx="6" cy="17.5" r="2.8" />
            <path d="M8.4 8 20.5 18M8.4 16 20.5 6" />
        </>
    ),
    "image.embed": () => (
        <>
            <path d="M7.5 4.5h-3v15h3M16.5 4.5h3v15h-3" />
            <path d="M8.5 12h.01M12 12h.01M15.5 12h.01" stroke-width="3" />
        </>
    ),
    "image.detect": () => (
        <>
            <path d="M3 8V5.5A2.5 2.5 0 0 1 5.5 3H8M16 3h2.5A2.5 2.5 0 0 1 21 5.5V8M21 16v2.5a2.5 2.5 0 0 1-2.5 2.5H16M8 21H5.5A2.5 2.5 0 0 1 3 18.5V16" />
            <rect x="8" y="8" width="8" height="8" rx="1" />
        </>
    ),
    mesh: () => <Cube />,
    "mesh.generate": () => (
        <>
            <Cube x={10} y={6} size={14} />
            {spark(19, 5)}
        </>
    ),
    "mesh.reconstruct": () => (
        <>
            <Cube x={12} y={3} size={10} />
            <path d="M4 14.5a8 4.5 0 0 0 16 0" />
            <path d="M18 16.5l2-2.3 2 2.3" />
        </>
    ),
    "mesh.rig": () => (
        <>
            <circle cx="12" cy="4.5" r="2" />
            <path d="M12 6.5v7M12 13.5l-4 7M12 13.5l4 7M5.5 9.5 12 11l6.5-1.5" />
            <path d="M5.5 9.5h.01M18.5 9.5h.01M8 20.5h.01M16 20.5h.01M12 13.5h.01" stroke-width="3" />
        </>
    ),
    music: () => (
        <>
            <circle cx="6.5" cy="18" r="2.8" />
            <circle cx="17.5" cy="16" r="2.8" />
            <path d="M9.3 18V6l11-2.5V16" />
        </>
    ),
    sound: () => <path d="M3.5 10v4M7.75 6.5v11M12 3.5v17M16.25 7.5v9M20.5 10.5v3" />,
    speech: () => (
        <>
            <rect x="9" y="3" width="6" height="11" rx="3" />
            <path d="M5.5 11a6.5 6.5 0 0 0 13 0M12 17.5V21M8.5 21h7" />
        </>
    ),
    video: () => (
        <>
            <rect x="3" y="5" width="18" height="14" rx="2" />
            <path d="M10.5 9.2v5.6l4.6-2.8z" />
        </>
    ),
    chat: () => (
        <>
            <path d="M5 4.5h14a2 2 0 0 1 2 2v9a2 2 0 0 1-2 2h-8l-4.5 3.5v-3.5H5a2 2 0 0 1-2-2v-9a2 2 0 0 1 2-2z" />
            <path d="M8 11h.01M12 11h.01M16 11h.01" stroke-width="3" />
        </>
    ),
    plain: () => <path d="M12 3.5 20.5 12 12 20.5 3.5 12z" />,
};

export function KindIcon({ kind }: { kind: string }) {
    const { name, family } = kindIcon(kind);
    return (
        <span class={`kind-icon kind-icon-${family ?? "other"}`} title={kindWords[kind] ?? kind}>
            <svg viewBox="0 0 24 24" width="16" height="16" aria-hidden="true" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">
                {drawings[name]()}
            </svg>
        </span>
    );
}
