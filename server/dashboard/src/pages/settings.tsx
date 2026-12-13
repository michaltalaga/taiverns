// A tAIvern's settings, for its owner: how long a quest waits for a quest giver that went with the only copy of its input
// files, before it is cancelled (CONTEXT.md, decision 51), which a quest giver may set for its own quests; and how long
// the tAIvern's bucket keeps quests' inputs and loot and removed models' files (decision 61).

import { clientAwayDefaultSeconds, clientAwayMaxSeconds, type KeepTimes, keepInputsDefaultSeconds, keepModelFilesDefaultSeconds, keepOutputsDefaultSeconds, keepUnusedSeconds, type Pool, type PoolSettings } from "@taiverns/shared";
import { useState } from "preact/hooks";
import { api } from "../api";
import { ErrorNote, Loading, Section } from "../components/ui";
import { useAction, useLoad } from "../hooks";
import { keepForm, keepRequest, settingsForm, settingsRequest, shortenedTimes } from "../settings-form";

/** The server's times, which a tAIvern with none of its own goes by. */
export const defaultTimes: KeepTimes = { inputsSeconds: keepInputsDefaultSeconds, outputsSeconds: keepOutputsDefaultSeconds, modelFilesSeconds: keepModelFilesDefaultSeconds, unusedSeconds: keepUnusedSeconds };

const daySeconds = 24 * 60 * 60;

export function SettingsTab({ pool }: { pool: Pool }) {
    const settings = useLoad(() => api.settings(pool.id), [pool.id]);
    if (settings.data === null) return settings.error === null ? <Loading /> : <ErrorNote error={settings.error} />;
    return (
        <Section title="Settings">
            <ClientAwayForm pool={pool} settings={settings.data} onSaved={settings.refresh} />
            <KeepFilesForm pool={pool} settings={settings.data} onSaved={settings.refresh} />
        </Section>
    );
}

function KeepFilesForm({ pool, settings, onSaved }: { pool: Pool; settings: PoolSettings; onSaved: () => Promise<void> }) {
    const [form, setForm] = useState(() => keepForm(settings));
    const request = keepRequest(form);
    const changed = request !== null && (request.keepInputsSeconds !== settings.keepInputsSeconds || request.keepOutputsSeconds !== settings.keepOutputsSeconds || request.keepModelFilesSeconds !== settings.keepModelFilesSeconds);
    const now: KeepTimes = { ...defaultTimes, inputsSeconds: settings.keepInputsSeconds ?? defaultTimes.inputsSeconds, outputsSeconds: settings.keepOutputsSeconds ?? defaultTimes.outputsSeconds, modelFilesSeconds: settings.keepModelFilesSeconds ?? defaultTimes.modelFilesSeconds };
    const shorter = request === null ? [] : shortenedTimes(now, request, defaultTimes);
    const save = useAction(async () => {
        await api.updateSettings(pool.id, request!);
        await onSaved();
    });
    const field = (name: keyof typeof form, label: string, defaultSeconds: number, hint: string) => (
        <>
            <label for={`keep-${name}`}>{label}</label>
            <input
                id={`keep-${name}`}
                type="text"
                inputMode="decimal"
                autoComplete="off"
                value={form[name]}
                placeholder={`${defaultSeconds / daySeconds}, the default`}
                onInput={(event) => setForm((current) => ({ ...current, [name]: (event.target as HTMLInputElement).value }))}
            />
            <p class="muted small">{hint}</p>
        </>
    );

    return (
        <form
            class="card form"
            onSubmit={(event) => {
                event.preventDefault();
                if (changed && (shorter.length === 0 || window.confirm(`This shortens how long ${pool.name} keeps ${shorter.join(" and ")}. Quests that have already ended go by the new time too, so their files past it are deleted within minutes. Save?`))) void save.run();
            }}
        >
            <h2>How long the bucket keeps files</h2>
            <p class="muted small">
                The tAIvern deletes from its bucket the files nothing needs any more, once their time has passed: a file that another quest, or a model, still needs stays. A quest whose files are gone keeps its record and their hashes,
                but can't be replayed from the bucket, nor its pictures shown. Leave a time empty for the default.
            </p>
            {field("inputsDays", "Days a quest's inputs are kept after it ends", defaultTimes.inputsSeconds, "Its input documents and files. 0 deletes them as the quest ends.")}
            {field("outputsDays", "Days a quest's loot is kept after it ends", defaultTimes.outputsSeconds, "Its output documents and files, with the seed and settings they ran with. At least an hour (0.0417 days), for its quest giver to collect it.")}
            {field("modelFilesDays", "Days a removed model version's files are kept", defaultTimes.modelFilesSeconds, "After the last version that names them is removed, on the Models tab.")}
            <p class="muted small">Each from 0 to 3650 days, ten years. A file nothing names at all, uploaded for a quest that never came, goes a day after it came. The Storage tab shows what goes when.</p>
            <ErrorNote error={save.error} />
            <div class="form-actions">
                <button type="submit" class="button button-primary" disabled={save.busy || !changed}>
                    {save.busy ? "Saving…" : "Save"}
                </button>
            </div>
        </form>
    );
}

function ClientAwayForm({ pool, settings, onSaved }: { pool: Pool; settings: PoolSettings; onSaved: () => Promise<void> }) {
    const [form, setForm] = useState(() => settingsForm(settings));
    const request = settingsRequest(form);
    const changed = request !== null && request.clientAwaySeconds !== settings.clientAwaySeconds;
    const save = useAction(async () => {
        await api.updateSettings(pool.id, request!);
        await onSaved();
    });

    return (
        <form
            class="card form"
            onSubmit={(event) => {
                event.preventDefault();
                if (changed) void save.run();
            }}
        >
            <h2>When a quest giver goes away</h2>
            <p class="muted small">
                A quest whose input files only its quest giver has, with no bucket holding them, waits while that quest giver is away, as when it starts again. If it isn't back in time, the quest is cancelled, and says why. A quest
                giver can give its own quests another time when it posts them.
            </p>
            <label for="client-away-minutes">Minutes a quest waits for its quest giver</label>
            <input
                id="client-away-minutes"
                type="text"
                inputMode="decimal"
                autoComplete="off"
                value={form.clientAwayMinutes}
                placeholder={`${clientAwayDefaultSeconds / 60}, the default`}
                onInput={(event) => setForm({ clientAwayMinutes: (event.target as HTMLInputElement).value })}
            />
            <p class="muted small">
                From 1 to {clientAwayMaxSeconds / 60} minutes, a week. Leave it empty for the default, {clientAwayDefaultSeconds / 60} minutes. A quest whose quest giver is already away keeps the time it was given.
            </p>
            <ErrorNote error={save.error} />
            <div class="form-actions">
                <button type="submit" class="button button-primary" disabled={save.busy || !changed}>
                    {save.busy ? "Saving…" : "Save"}
                </button>
            </div>
        </form>
    );
}
