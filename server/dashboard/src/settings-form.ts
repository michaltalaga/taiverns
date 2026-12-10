// What the form for a tAIvern's settings sends: how long a quest waits for a quest giver that went with the only copy of
// its input files, in minutes as its owner types them, or nothing for the server's default.

import { clientAwayMaxSeconds, clientAwayMinSeconds, type PoolSettings, type UpdatePoolSettingsRequest } from "@taiverns/shared";

export interface SettingsForm {
    /** Minutes, as typed; empty for the server's default. */
    clientAwayMinutes: string;
}

/** The form, filled in with the settings as they are. */
export function settingsForm(settings: PoolSettings): SettingsForm {
    return { clientAwayMinutes: settings.clientAwaySeconds === null ? "" : String(settings.clientAwaySeconds / 60) };
}

/** The request the form makes, or null while what is typed isn't a number of minutes from a minute to a week. */
export function settingsRequest(form: SettingsForm): UpdatePoolSettingsRequest | null {
    const typed = form.clientAwayMinutes.trim();
    if (typed === "") return { clientAwaySeconds: null };
    if (!/^\d+(\.\d+)?$/.test(typed)) return null;
    const seconds = Math.round(Number(typed) * 60);
    return seconds >= clientAwayMinSeconds && seconds <= clientAwayMaxSeconds ? { clientAwaySeconds: seconds } : null;
}
