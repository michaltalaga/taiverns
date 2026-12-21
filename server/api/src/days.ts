// Days in UTC, as the pool's stats tally them: counted since the epoch in storage, written `YYYY-MM-DD` on the wire.

export const dayMs = 24 * 60 * 60 * 1000;

const dayPattern = /^\d{4}-\d{2}-\d{2}$/;

/** The day, counted since the epoch, as `YYYY-MM-DD`. */
export function dayText(day: number): string {
    return new Date(day * dayMs).toISOString().slice(0, 10);
}

/** The day written `YYYY-MM-DD`, counted since the epoch; null for text that names no day of the calendar. */
export function dayNumber(text: string): number | null {
    if (!dayPattern.test(text)) return null;
    const day = Date.parse(`${text}T00:00:00Z`) / dayMs;
    return Number.isInteger(day) && dayText(day) === text ? day : null;
}
