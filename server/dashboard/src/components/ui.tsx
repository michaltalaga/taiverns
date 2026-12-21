// The small parts the pages are built of.

import type { ComponentChildren } from "preact";
import { useState } from "preact/hooks";
import { ago, day, nearlyFull, share, timeOfDay, when } from "../format";
import type { Tone } from "../words";

export function Chip({ tone, title, children }: { tone: Tone; title?: string; children: ComponentChildren }) {
    return (
        <span class={`chip chip-${tone}`} title={title}>
            {children}
        </span>
    );
}

/** A coloured dot and a label: what a peon or a quest is doing. */
export function Status({ tone, label, title, pulse = false }: { tone: Tone; label: string; title?: string; pulse?: boolean }) {
    return (
        <span class={`status status-${tone}`} title={title}>
            <span class={pulse ? "dot pulse" : "dot"} aria-hidden="true" />
            {label}
        </span>
    );
}

export function Time({ instant, now }: { instant: string; now: number }) {
    return (
        <time dateTime={instant} title={when(instant)}>
            {ago(instant, now)}
        </time>
    );
}

/** When something happened, by the clock: its time of day, after its day unless that is the day of `sameDayAs`, and the whole date on hover. */
export function ClockTime({ instant, sameDayAs }: { instant: string; sameDayAs: number }) {
    return (
        <time dateTime={instant} title={when(instant)}>
            {timeOfDay(instant, sameDayAs)}
        </time>
    );
}

/** The day something happened, with its time on hover. */
export function Day({ instant }: { instant: string }) {
    return (
        <time dateTime={instant} title={when(instant)}>
            {day(instant)}
        </time>
    );
}

/** Steps done out of how many; with no count, a bar that moves to show work under way. */
export function ProgressBar({ step, steps, label }: { step: number | null; steps: number | null; label?: string }) {
    const known = step !== null && steps !== null && steps > 0;
    const percent = known ? Math.min(100, Math.round((step / steps) * 100)) : null;
    return (
        <div class="progress" role="progressbar" aria-label={label ?? "Progress"} aria-valuemin={0} aria-valuemax={100} aria-valuenow={percent ?? undefined}>
            <div class={percent === null ? "progress-fill indeterminate" : "progress-fill"} style={percent === null ? undefined : { width: `${percent}%` }} />
        </div>
    );
}

/** Memory in use out of the total, with what is free; only the total where the driver doesn't say what is free. */
export function MemoryBar({ label, free, total }: { label: string; free: number | null; total: number }) {
    const used = free === null ? null : Math.max(0, total - free);
    return <UsageBar label={label} percent={used === null ? 0 : share(used, total)} text={used === null ? `${formatGb(total)}, use unknown` : `${formatGb(used)} of ${formatGb(total)} in use`} />;
}

/** A store's use as a bar, with its label and what it holds in words: a machine's memory, a peon's model cache. */
export function UsageBar({ label, percent, text, title }: { label: string; percent: number; text: string; title?: string }) {
    return (
        <div class="memory" title={title}>
            <div class="memory-label">
                <span>{label}</span>
                <span class="muted">{text}</span>
            </div>
            <div class={`memory-bar ${percent >= nearlyFull ? "memory-full" : ""}`}>
                <div class="memory-fill" style={{ width: `${percent}%` }} />
            </div>
        </div>
    );
}

function formatGb(value: number): string {
    return `${Number(value.toFixed(1))} GB`;
}

export function Tile({ label, value, hint, tone, href }: { label: string; value: ComponentChildren; hint?: ComponentChildren; tone?: Tone; href?: string }) {
    const body = (
        <>
            <div class="tile-value">{value}</div>
            <div class="tile-label">{label}</div>
            {hint !== undefined && <div class="tile-hint">{hint}</div>}
        </>
    );
    const className = `tile ${tone === undefined ? "" : `tile-${tone}`}`;
    return href === undefined ? <div class={className}>{body}</div> : (
        <a class={`${className} tile-link`} href={href}>
            {body}
        </a>
    );
}

export function Section({ title, count, actions, children, id }: { title: ComponentChildren; count?: number; actions?: ComponentChildren; children: ComponentChildren; id?: string }) {
    return (
        <section class="section" id={id}>
            <header class="section-header">
                <h2>
                    {title}
                    {count !== undefined && <span class="count">{count}</span>}
                </h2>
                {actions !== undefined && <div class="section-actions">{actions}</div>}
            </header>
            {children}
        </section>
    );
}

/** What an empty list means, and what to do about it. */
export function Empty({ title, children }: { title: string; children?: ComponentChildren }) {
    return (
        <div class="empty">
            <p class="empty-title">{title}</p>
            {children !== undefined && <div class="empty-body">{children}</div>}
        </div>
    );
}

/** The page for an address that names none, and for one the signed-in key doesn't open. */
export function NotFound() {
    return (
        <main class="page">
            <Empty title="There is no such page.">
                <a href="#/">Back to your tAIverns</a>
            </Empty>
        </main>
    );
}

export function ErrorNote({ error, children }: { error: Error | null; children?: ComponentChildren }) {
    if (error === null) return null;
    return (
        <p class="error-note" role="alert">
            {children ?? error.message}
        </p>
    );
}

export function Loading({ label = "Loading…" }: { label?: string }) {
    return (
        <p class="loading" aria-live="polite">
            <span class="spinner" aria-hidden="true" />
            {label}
        </p>
    );
}

/** A button that copies text, and says so. */
export function Copy({ text, label = "Copy" }: { text: string; label?: string }) {
    const [copied, setCopied] = useState(false);
    const copy = async () => {
        try {
            await navigator.clipboard.writeText(text);
        } catch {
            const area = document.createElement("textarea");
            area.value = text;
            document.body.append(area);
            area.select();
            document.execCommand("copy");
            area.remove();
        }
        setCopied(true);
        window.setTimeout(() => setCopied(false), 1500);
    };
    return (
        <button type="button" class="button button-small" onClick={copy}>
            {copied ? "Copied" : label}
        </button>
    );
}

/** An id, cut short, which copies in full. */
export function IdLine({ label, id }: { label: string; id: string }) {
    return (
        <div class="id-line">
            <span class="muted">{label}</span>
            <code class="id" title={id}>
                {id}
            </code>
            <Copy text={id} />
        </div>
    );
}

/** JSON, laid out to read; long values fold. */
export function JsonView({ value, label }: { value: unknown; label: string }) {
    const text = JSON.stringify(value, null, 2) ?? "null";
    const long = text.split("\n").length > 24;
    const [open, setOpen] = useState(!long);
    return (
        <div class="json">
            <pre class={open ? "" : "folded"} aria-label={label}>
                {text}
            </pre>
            {long && (
                <button type="button" class="button button-small json-toggle" onClick={() => setOpen(!open)}>
                    {open ? "Show less" : "Show all"}
                </button>
            )}
        </div>
    );
}

/** Label and value pairs. */
export function Facts({ children }: { children: ComponentChildren }) {
    return <dl class="facts">{children}</dl>;
}

export function Fact({ label, children }: { label: string; children: ComponentChildren }) {
    return (
        <div class="fact">
            <dt>{label}</dt>
            <dd>{children}</dd>
        </div>
    );
}

/** A page's top: what it is, and the way back. */
/** A page's way back, its title, and what goes under it; `corner`, what goes level with the title, at the right. */
export function PageHeader({ back, title, corner, children }: { back?: { href: string; label: string }; title: ComponentChildren; corner?: ComponentChildren; children?: ComponentChildren }) {
    return (
        <header class="page-header">
            {back !== undefined && (
                <a class="back" href={back.href}>
                    ‹ {back.label}
                </a>
            )}
            {corner === undefined ? <h1>{title}</h1> : (
                <div class="page-title">
                    <h1>{title}</h1>
                    {corner}
                </div>
            )}
            {children}
        </header>
    );
}
