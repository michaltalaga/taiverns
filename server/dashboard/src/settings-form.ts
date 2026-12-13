// What the forms for a tAIvern's settings send: how long a quest waits for a quest giver that went with the only copy of
// its input files, in minutes as its owner types them; and how long its store keeps quests' files and removed models'
// files, in days (CONTEXT.md, decision 60). Nothing typed is the server's default.

import { clientAwayMaxSeconds, clientAwayMinSeconds, type KeepTimes, keepMaxSeconds, keepOutputsMinSeconds, type PoolSettings, type UpdatePoolSettingsRequest } from "@taiverns/shared";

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

const daySeconds = 24 * 60 * 60;

/** How long the store keeps files, in days as typed; empty for the server's default. */
export interface KeepForm {
    inputsDays: string;
    outputsDays: string;
    modelFilesDays: string;
}

/** What the keep form sends: all three times, each in seconds, or null for the server's default. */
export type KeepRequest = Required<Pick<UpdatePoolSettingsRequest, "keepInputsSeconds" | "keepOutputsSeconds" | "keepModelFilesSeconds">>;

/** The form, filled in with the settings as they are. */
export function keepForm(settings: PoolSettings): KeepForm {
    const days = (seconds: number | null) => (seconds === null ? "" : String(seconds / daySeconds));
    return { inputsDays: days(settings.keepInputsSeconds), outputsDays: days(settings.keepOutputsSeconds), modelFilesDays: days(settings.keepModelFilesSeconds) };
}

/** The request the form makes, or null while a time typed isn't a number of days the server takes: from none, loot from an hour, to ten years. */
export function keepRequest(form: KeepForm): KeepRequest | null {
    const inputs = keepSeconds(form.inputsDays, 0);
    const outputs = keepSeconds(form.outputsDays, keepOutputsMinSeconds);
    const modelFiles = keepSeconds(form.modelFilesDays, 0);
    if (inputs === null || outputs === null || modelFiles === null) return null;
    return { keepInputsSeconds: inputs.seconds, keepOutputsSeconds: outputs.seconds, keepModelFilesSeconds: modelFiles.seconds };
}

/** Days as typed, in seconds; null seconds for nothing typed; null for what the server wouldn't take. */
function keepSeconds(typed: string, min: number): { seconds: number | null } | null {
    const text = typed.trim();
    if (text === "") return { seconds: null };
    if (!/^\d+(\.\d+)?$/.test(text)) return null;
    const seconds = Math.round(Number(text) * daySeconds);
    return seconds >= min && seconds <= keepMaxSeconds ? { seconds } : null;
}

/** Which of the times the request makes shorter than they are now, its own or the server's: the files of quests already ended go by the shorter time too. */
export function shortenedTimes(now: KeepTimes, request: KeepRequest, defaults: KeepTimes): ("inputs" | "loot" | "model files")[] {
    const shorter: ("inputs" | "loot" | "model files")[] = [];
    if ((request.keepInputsSeconds ?? defaults.inputsSeconds) < now.inputsSeconds) shorter.push("inputs");
    if ((request.keepOutputsSeconds ?? defaults.outputsSeconds) < now.outputsSeconds) shorter.push("loot");
    if ((request.keepModelFilesSeconds ?? defaults.modelFilesSeconds) < now.modelFilesSeconds) shorter.push("model files");
    return shorter;
}
