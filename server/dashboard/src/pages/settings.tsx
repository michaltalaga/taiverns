// A tAIvern's settings, for its owner: how long a quest waits for a quest giver that went with the only copy of its input
// files, before it is cancelled (CONTEXT.md, decision 50). A quest giver may give its own quests another time.

import { clientAwayDefaultSeconds, clientAwayMaxSeconds, type Pool, type PoolSettings } from "@taiverns/shared";
import { useState } from "preact/hooks";
import { api } from "../api";
import { ErrorNote, Loading, Section } from "../components/ui";
import { useAction, useLoad } from "../hooks";
import { settingsForm, settingsRequest } from "../settings-form";

export function SettingsTab({ pool }: { pool: Pool }) {
    const settings = useLoad(() => api.settings(pool.id), [pool.id]);
    if (settings.data === null) return settings.error === null ? <Loading /> : <ErrorNote error={settings.error} />;
    return (
        <Section title="Settings">
            <ClientAwayForm pool={pool} settings={settings.data} onSaved={settings.refresh} />
        </Section>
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
