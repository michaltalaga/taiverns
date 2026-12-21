// Times, durations and sizes, as people read them.

/** "just now", "12 s ago", "5 min ago", "3 h ago", "2 days ago"; or "in 40 s" for a time ahead. */
export function ago(instant: string, now: number): string {
    const seconds = Math.round((now - Date.parse(instant)) / 1000);
    if (seconds < 0) return `in ${span(-seconds)}`;
    if (seconds < 5) return "just now";
    return `${span(seconds)} ago`;
}

function span(seconds: number): string {
    if (seconds < 60) return `${seconds} s`;
    const minutes = Math.floor(seconds / 60);
    if (minutes < 60) return `${minutes} min`;
    const hours = Math.floor(minutes / 60);
    if (hours < 48) return `${hours} h`;
    return `${Math.floor(hours / 24)} days`;
}

/** "850 ms", "42 s", "1 min 32 s", "2 h 5 min". */
export function duration(milliseconds: number): string {
    if (milliseconds < 1000) return `${Math.round(milliseconds)} ms`;
    const seconds = Math.round(milliseconds / 1000);
    if (seconds < 60) return `${seconds} s`;
    const minutes = Math.floor(seconds / 60);
    if (minutes < 60) return seconds % 60 === 0 ? `${minutes} min` : `${minutes} min ${seconds % 60} s`;
    const hours = Math.floor(minutes / 60);
    return minutes % 60 === 0 ? `${hours} h` : `${hours} h ${minutes % 60} min`;
}

/** From this long on, `roughDuration` leaves out the seconds. */
const secondsShownBelowMs = 10 * 60 * 1000;

/** As `duration`, but to the minute from ten minutes on: "42 s", "3 min 5 s", "16 min", "2 h 5 min". */
export function roughDuration(milliseconds: number): string {
    return milliseconds < secondsShownBelowMs ? duration(milliseconds) : duration(Math.round(milliseconds / 60_000) * 60_000);
}

/** The time between two instants, or from one until now. */
export function between(from: string, to: string | null, now: number): string {
    return duration((to === null ? now : Date.parse(to)) - Date.parse(from));
}

/** "512 B", "34 KB", "2.4 MB", "1.2 GB", in powers of 1000. */
export function bytes(value: number): string {
    const units = ["B", "KB", "MB", "GB", "TB"];
    let size = value;
    let unit = 0;
    while (size >= 1000 && unit < units.length - 1) {
        size /= 1000;
        unit++;
    }
    return `${unit === 0 ? size : Number(size.toFixed(size < 10 ? 1 : 0))} ${units[unit]}`;
}

/** How much of a store is in use, in whole percent from 0 to 100: none of a store of no size. */
export function share(used: number, total: number): number {
    if (!(total > 0)) return 0;
    return Math.min(100, Math.max(0, Math.round((used / total) * 100)));
}

/** The share in use from which a store shows as nearly full. */
export const nearlyFull = 90;

/** A date and time in the reader's own zone and language. */
export function when(instant: string): string {
    return new Date(instant).toLocaleString(undefined, { dateStyle: "medium", timeStyle: "medium" });
}

/** The time of day, in the reader's own zone and language, after its day unless that is the day of `sameDayAs`. */
export function timeOfDay(instant: string, sameDayAs: number): string {
    const date = new Date(instant);
    const time = date.toLocaleTimeString(undefined, { timeStyle: "medium" });
    return date.toDateString() === new Date(sameDayAs).toDateString() ? time : `${day(instant)}, ${time}`;
}

/** The day alone, in the reader's own zone and language: when something happened, where the time of day doesn't matter. */
export function day(instant: string): string {
    return new Date(instant).toLocaleDateString(undefined, { dateStyle: "medium" });
}

/** The first characters of an id, enough to tell it apart on a page. */
export function shortId(id: string): string {
    return id.length <= 8 ? id : id.slice(0, 8);
}
