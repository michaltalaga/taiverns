// A pool's board's storage in its Durable Object's SQLite database. The calls are synchronous; the methods are async
// only to fit the BoardStore interface.

import type { AccountStoreKind, JobFilters, JobState, KeptFor, Sha256 } from "@taiverns/shared";
import type { AttemptRow, AttemptTallyRow, BoardStore, DeletedFileRow, FileRow, JobFileRole, JobQuery, JobRow, KeptFileQuery, KeptFileRow, ModelRow, ModelVersionRow, SettingsRow, StorageStateRow, StoreAuthorizationRow, StoreConfigRow, StoreSignIn, UploadRow, WorkerRow, WorkerStatsRow } from "./board-store";
import { dayMs } from "./days";
import { addMissingColumns, dropColumns, fromJson, fromNullableJson, hasColumn, integer, nullableInteger, nullableText, type Row, SqliteTable, text, toJson } from "./sqlite";

const schema = `
create table if not exists jobs (
    seq integer primary key autoincrement,
    id text not null unique,
    pool_id text not null,
    account_id text not null,
    key_id text not null,
    kind text not null,
    todos text not null,
    model text,
    model_version text,
    requirements text not null,
    priority text not null,
    timeout_seconds integer,
    max_attempts integer not null,
    idempotency_key text,
    tags text not null default '[]',
    client_away_seconds integer,
    client_away_ends_at integer,
    state text not null,
    attempts integer not null,
    worker_id text,
    last_worker_id text,
    started_at integer,
    lease_expires_at integer,
    deadline_at integer,
    progress text,
    result text,
    error text,
    created_at integer not null,
    updated_at integer not null,
    ended_at integer,
    deleted_at integer
);
create index if not exists jobs_by_state on jobs(state, seq);
create index if not exists jobs_by_worker on jobs(worker_id) where state in ('leased', 'running');
create index if not exists jobs_by_end on jobs(ended_at) where ended_at is not null;
create index if not exists jobs_by_account on jobs(account_id, seq);
create table if not exists attempts (
    job_id text not null,
    number integer not null,
    worker_id text not null,
    leased_at integer not null,
    ended_at integer,
    outcome text,
    error text,
    record text,
    primary key (job_id, number)
);
create table if not exists workers (
    id text primary key,
    account_id text not null,
    connection_id text,
    version text,
    plugins text,
    machine text,
    loaded_files text not null default '[]',
    files_on_disk text not null default '[]',
    cache text,
    downloads_models integer not null default 1,
    serves_page integer not null default 0,
    ready_since integer,
    last_seen_at integer not null
);
create table if not exists files (
    sha256 text primary key,
    size integer not null,
    added_at integer not null
);
create table if not exists uploads (
    token_hash text primary key,
    sha256 text not null,
    size integer not null,
    account_id text,
    expires_at integer not null,
    method text not null default 'single',
    object_key text not null default '',
    multipart_id text,
    part_bytes integer
);
create table if not exists settings (
    id integer primary key check (id = 1),
    client_away_seconds integer,
    keep_inputs_seconds integer,
    keep_outputs_seconds integer,
    keep_model_files_seconds integer
);
create table if not exists file_store (
    id integer primary key check (id = 1),
    kind text not null default 's3',
    config text,
    connected_at integer not null
);
create table if not exists store_authorizations (
    state_hash text primary key,
    kind text not null,
    redirect_uri text not null,
    expires_at integer not null,
    outcome text
);
create table if not exists models (
    name text primary key,
    current integer not null,
    created_at integer not null,
    updated_at integer not null,
    removed_at integer
);
create table if not exists model_versions (
    name text not null,
    version integer not null,
    plugin text not null,
    plugin_version text,
    kinds text not null,
    files text not null,
    requirements text not null,
    licence text,
    defaults text not null,
    source text,
    account_id text,
    key_id text,
    created_at integer not null,
    removed_at integer,
    primary key (name, version)
);
create table if not exists job_files (
    job_id text not null,
    sha256 text not null,
    role text not null,
    primary key (job_id, sha256, role)
);
create index if not exists job_files_by_file on job_files(sha256);
create table if not exists deleted_files (
    sha256 text primary key,
    size integer not null,
    deleted_at integer not null,
    kept_for text not null
);
create index if not exists deleted_files_by_time on deleted_files(deleted_at);
create table if not exists storage_state (
    id integer primary key check (id = 1),
    since integer not null,
    claim_id text not null,
    claimed_store text,
    claimed_at integer,
    deleted_files integer not null default 0,
    deleted_bytes integer not null default 0,
    problem text,
    sweep_at integer default 0
);
`;

/**
 * What an attempt is tallied by for the pool's stats (`StatsTally`): the day it ended, its job's kind, model version and
 * quest giver, its worker and how it ended; then what it adds up. A job with no model is tallied under the model '' and
 * version 0, since a null in a primary key conflicts with no other.
 */
const tallyByDay = {
    key: ["day", "kind", "model", "model_version", "key_id", "worker_id", "outcome"],
    sums: ["attempts", "todos", "ms"],
    /** The attempt's values, `attempt` of a trigger or the table, for the key's columns and then the sums' (`sign` times). */
    values: (attempt: string, sign: 1 | -1) => [
        `${attempt}.ended_at / ${dayMs}`,
        "jobs.kind",
        "coalesce(jobs.model, '')",
        "coalesce(json_extract(jobs.model_version, '$.version'), 0)",
        "jobs.key_id",
        `${attempt}.worker_id`,
        `${attempt}.outcome`,
        `${sign}`,
        `${sign} * json_array_length(jobs.todos)`,
        `${sign} * (${attempt}.ended_at - ${attempt}.leased_at)`,
    ],
};
const tallyByDayColumns = [...tallyByDay.key, ...tallyByDay.sums].join(", ");

/**
 * Tallies of what the board holds, which the dashboard shows every few seconds: its jobs by state, and each worker's
 * attempts by how they ended. Triggers keep them as rows change, so that reading them never reads every job and attempt
 * the board ever held.
 */
const tallies = `
create table if not exists job_counts (
    state text primary key,
    jobs integer not null
);
create trigger if not exists jobs_counted_on_insert after insert on jobs begin ${countJob("new", 1)} end;
create trigger if not exists jobs_counted_on_update after update of state, deleted_at on jobs begin ${countJob("old", -1)} ${countJob("new", 1)} end;
create trigger if not exists jobs_counted_on_delete after delete on jobs begin ${countJob("old", -1)} end;
create table if not exists worker_tallies (
    worker_id text primary key,
    ended integer not null,
    succeeded integer not null,
    failed integer not null,
    lost integer not null,
    succeeded_ms integer not null
);
create trigger if not exists attempts_tallied_on_insert after insert on attempts begin ${tallyAttempt("new", 1)} end;
create trigger if not exists attempts_tallied_on_update after update of worker_id, leased_at, ended_at, outcome on attempts begin ${tallyAttempt("old", -1)} ${tallyAttempt("new", 1)} end;
create trigger if not exists attempts_tallied_on_delete after delete on attempts begin ${tallyAttempt("old", -1)} end;
create table if not exists job_filter_values (
    field text not null,
    value text not null,
    jobs integer not null,
    primary key (field, value)
);
create trigger if not exists job_filter_values_on_insert after insert on jobs begin ${countFilterValues("new", 1)} end;
create trigger if not exists job_filter_values_on_update after update of kind, model, tags, deleted_at on jobs begin ${countFilterValues("old", -1)} ${countFilterValues("new", 1)} end;
create trigger if not exists job_filter_values_on_delete after delete on jobs begin ${countFilterValues("old", -1)} end;
create table if not exists attempt_tallies (
    day integer not null,
    kind text not null,
    model text not null,
    model_version integer not null,
    key_id text not null,
    worker_id text not null,
    outcome text not null,
    attempts integer not null,
    todos integer not null,
    ms integer not null,
    primary key (day, kind, model, model_version, key_id, worker_id, outcome)
);
create trigger if not exists attempts_tallied_by_day_on_insert after insert on attempts begin ${tallyAttemptByDay("new", 1)} end;
create trigger if not exists attempts_tallied_by_day_on_update after update of worker_id, leased_at, ended_at, outcome on attempts begin ${tallyAttemptByDay("old", -1)} ${tallyAttemptByDay("new", 1)} end;
create trigger if not exists attempts_tallied_by_day_on_delete after delete on attempts begin ${tallyAttemptByDay("old", -1)} end;
`;

/** Counts the job, `row` of a trigger, in its state's tally, or takes it out (`sign` -1); a deleted job counts in none. */
function countJob(row: "new" | "old", sign: 1 | -1): string {
    return `insert into job_counts (state, jobs) select ${row}.state, ${sign} where ${row}.deleted_at is null
        on conflict (state) do update set jobs = jobs + excluded.jobs;`;
}

/** Counts the job's kind, model and tags, `row` of a trigger, each in its own tally, or takes them out (`sign` -1); a deleted job counts in none. */
function countFilterValues(row: "new" | "old", sign: 1 | -1): string {
    return `insert into job_filter_values (field, value, jobs)
        select 'kind', ${row}.kind, ${sign} where ${row}.deleted_at is null
        union all select 'model', ${row}.model, ${sign} where ${row}.deleted_at is null and ${row}.model is not null
        union all select 'tag', json_each.value, ${sign} from json_each(${row}.tags) where ${row}.deleted_at is null
        on conflict (field, value) do update set jobs = jobs + excluded.jobs;`;
}

/** Counts the attempt, `row` of a trigger, in its worker's tally once it ended, or takes it out (`sign` -1). */
function tallyAttempt(row: "new" | "old", sign: 1 | -1): string {
    return `insert into worker_tallies (worker_id, ended, succeeded, failed, lost, succeeded_ms)
        select ${row}.worker_id, ${sign}, ${sign} * (${row}.outcome = 'succeeded'), ${sign} * (${row}.outcome = 'failed'), ${sign} * (${row}.outcome in ('lost', 'timedOut')), ${sign} * (case when ${row}.outcome = 'succeeded' then ${row}.ended_at - ${row}.leased_at else 0 end)
        where ${row}.outcome is not null
        on conflict (worker_id) do update set ended = ended + excluded.ended, succeeded = succeeded + excluded.succeeded, failed = failed + excluded.failed, lost = lost + excluded.lost, succeeded_ms = succeeded_ms + excluded.succeeded_ms;`;
}

/** Fills the tallies of the jobs' kinds, models and tags, new to the board's storage, from the jobs it already holds. */
function fillFilterValues(sql: SqlStorage): void {
    sql.exec(
        `insert into job_filter_values (field, value, jobs)
         select 'kind', kind, count(*) from jobs where deleted_at is null group by kind
         union all select 'model', model, count(*) from jobs where deleted_at is null and model is not null group by model
         union all select 'tag', json_each.value, count(*) from jobs, json_each(jobs.tags) where deleted_at is null group by json_each.value`,
    );
}

/** Counts the attempt, `row` of a trigger, in its day's tally for the pool's stats once it ended, or takes it out (`sign` -1). */
function tallyAttemptByDay(row: "new" | "old", sign: 1 | -1): string {
    const sums = tallyByDay.sums.map((column) => `${column} = ${column} + excluded.${column}`).join(", ");
    return `insert into attempt_tallies (${tallyByDayColumns})
        select ${tallyByDay.values(row, sign).join(", ")} from jobs where jobs.id = ${row}.job_id and ${row}.outcome is not null and ${row}.ended_at is not null
        on conflict (${tallyByDay.key.join(", ")}) do update set ${sums};`;
}

/** Fills the tallies for the pool's stats, new to the board's storage, from the attempts it already holds. */
function fillTalliesByDay(sql: SqlStorage): void {
    const values = tallyByDay.values("attempts", 1);
    const keys = values.slice(0, tallyByDay.key.length);
    const sums = values.slice(tallyByDay.key.length).map((value) => `sum(${value})`);
    sql.exec(
        `insert into attempt_tallies (${tallyByDayColumns})
         select ${[...keys, ...sums].join(", ")} from attempts join jobs on jobs.id = attempts.job_id where attempts.outcome is not null and attempts.ended_at is not null
         group by ${keys.map((_, index) => index + 1).join(", ")}`,
    );
}

/** Fills the tallies, new to the board's storage, from the jobs and attempts it already holds. */
function fillTallies(sql: SqlStorage): void {
    sql.exec("insert into job_counts (state, jobs) select state, count(*) from jobs where deleted_at is null group by state");
    sql.exec(
        `insert into worker_tallies (worker_id, ended, succeeded, failed, lost, succeeded_ms)
         select worker_id, count(*), sum(outcome = 'succeeded'), sum(outcome = 'failed'), sum(outcome in ('lost', 'timedOut')), coalesce(sum(case when outcome = 'succeeded' then ended_at - leased_at end), 0)
         from attempts where outcome is not null group by worker_id`,
    );
}

export class SqliteBoardStore extends SqliteTable implements BoardStore {
    /** `now`, when the board's storage is made or updated: the jobs of a board made before files were deleted count from then. */
    constructor(sql: SqlStorage, now: number = Date.now()) {
        super(sql);
        const tables = new Set(sql.exec<{ name: string }>("select name from sqlite_master where type = 'table'").toArray().map((row) => row.name));
        sql.exec(schema);
        // Tables made before models came (DESIGN.md, plan, step 2).
        addMissingColumns(sql, "jobs", { model_version: "text" });
        addMissingColumns(sql, "workers", { loaded_files: "text not null default '[]'", files_on_disk: "text not null default '[]'", cache: "text" });
        dropColumns(sql, "workers", ["loaded_model", "models_on_disk"]);
        // Tables made before a peon could leave its models to a person's yes.
        addMissingColumns(sql, "workers", { downloads_models: "integer not null default 1" });
        // Tables made before a peon's page opened on the dashboard.
        addMissingColumns(sql, "workers", { serves_page: "integer not null default 0" });
        // Tables made before a job waited for its client only so long. Their jobs start the time when the board next sees them wait.
        addMissingColumns(sql, "jobs", { client_away_seconds: "integer", client_away_ends_at: "integer" });
        sql.exec("create index if not exists jobs_by_client_away on jobs(client_away_ends_at) where state = 'queued' and client_away_ends_at is not null");
        // Tables made before jobs had tags: theirs have none.
        addMissingColumns(sql, "jobs", { tags: "text not null default '[]'" });
        // Tables made before jobs were deleted (CONTEXT.md, decision 71): a deleted job's idempotency key is free for a new job, and its row stays.
        addMissingColumns(sql, "jobs", { deleted_at: "integer" });
        sql.exec("drop index if exists jobs_by_idempotency_key");
        sql.exec("create unique index if not exists jobs_by_live_idempotency_key on jobs(account_id, idempotency_key) where idempotency_key is not null and deleted_at is null");
        addMissingColumns(sql, "uploads", { method: "text not null default 'single'", object_key: "text not null default ''", multipart_id: "text", part_bytes: "integer" });
        // Tables made before jobs had todos, when the board kept a job's input and result (CONTEXT.md, decision 55).
        if (hasColumn(sql, "jobs", "input")) moveToTodos(sql, Date.now());
        // Tables made before files were deleted (CONTEXT.md, decision 61): their jobs name the files they named, and count from now.
        addMissingColumns(sql, "settings", { keep_inputs_seconds: "integer", keep_outputs_seconds: "integer", keep_model_files_seconds: "integer" });
        addMissingColumns(sql, "models", { removed_at: "integer" });
        addMissingColumns(sql, "model_versions", { removed_at: "integer" });
        if (!tables.has("job_files")) nameJobFiles(sql);
        sql.exec("insert into storage_state (id, since, claim_id) values (1, ?, ?) on conflict (id) do nothing", now, crypto.randomUUID());
        // Tables made before a sign-in kept how it ended.
        addMissingColumns(sql, "store_authorizations", { outcome: "text" });
        // Tables made when a store could only be a bucket, kept in columns of its own (CONTEXT.md, decision 62).
        if (hasColumn(sql, "file_store", "endpoint")) {
            addMissingColumns(sql, "file_store", { kind: "text not null default 's3'", config: "text" });
            sql.exec("update file_store set config = json_object('endpoint', endpoint, 'bucket', bucket, 'accessKeyId', access_key_id, 'secretAccessKey', secret_access_key, 'region', region) where config is null");
            dropColumns(sql, "file_store", ["endpoint", "bucket", "access_key_id", "secret_access_key", "region"]);
        }
        // Tables made before the board kept when it sweeps its store next: the next wake sweeps, and keeps the time from then.
        addMissingColumns(sql, "storage_state", { sweep_at: "integer default 0" });
        // Tables made before a job kept who ran its latest attempt: each takes it from its attempts.
        if (!hasColumn(sql, "jobs", "last_worker_id")) {
            sql.exec("alter table jobs add column last_worker_id text");
            sql.exec("update jobs set last_worker_id = (select worker_id from attempts where job_id = jobs.id and number = jobs.attempts) where attempts > 0");
        }
        sql.exec("create index if not exists jobs_by_last_worker on jobs(last_worker_id, seq)");
        // Tables made before a job kept when its latest attempt started: each takes it from its attempts, unless it ended queued.
        if (!hasColumn(sql, "jobs", "started_at")) {
            sql.exec("alter table jobs add column started_at integer");
            sql.exec(`update jobs set started_at = (select leased_at from attempts where job_id = jobs.id and number = jobs.attempts)
                where attempts > 0 and state <> 'queued' and not (state = 'cancelled' and (select outcome from attempts where job_id = jobs.id and number = jobs.attempts) is not 'cancelled')`);
        }
        sql.exec("create index if not exists jobs_by_kind on jobs(kind, seq)");
        sql.exec("create index if not exists jobs_by_model on jobs(model, seq)");
        // Last, once every change above is made: the tallies count what the board holds from here on.
        sql.exec(tallies);
        if (!tables.has("job_counts")) fillTallies(sql);
        if (!tables.has("job_filter_values")) fillFilterValues(sql);
        if (!tables.has("attempt_tallies")) fillTalliesByDay(sql);
    }

    async insertJob(job: Omit<JobRow, "seq" | "deletedAt">): Promise<JobRow> {
        this.sql.exec(
            `insert into jobs (id, pool_id, account_id, key_id, kind, todos, model, model_version, requirements, priority, timeout_seconds, max_attempts, idempotency_key, tags, client_away_seconds, client_away_ends_at, state, attempts, worker_id, last_worker_id, started_at, lease_expires_at, deadline_at, progress, result, error, created_at, updated_at, ended_at)
             values (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`,
            job.id,
            job.poolId,
            job.accountId,
            job.keyId,
            job.kind,
            JSON.stringify(job.todos),
            job.model,
            toJson(job.modelVersion),
            JSON.stringify(job.requirements),
            JSON.stringify(job.priority),
            job.timeoutSeconds,
            job.maxAttempts,
            job.idempotencyKey,
            JSON.stringify(job.tags),
            job.clientAwaySeconds,
            job.clientAwayEndsAt,
            job.state,
            job.attempts,
            job.workerId,
            job.lastWorkerId,
            job.startedAt,
            job.leaseExpiresAt,
            job.deadlineAt,
            toJson(job.progress),
            toJson(job.result),
            toJson(job.error),
            job.createdAt,
            job.updatedAt,
            job.endedAt,
        );
        const stored = await this.getJob(job.id);
        if (stored === null) throw new Error(`The job ${job.id} wasn't stored.`);
        return stored;
    }

    async updateJob(job: JobRow): Promise<void> {
        this.sql.exec(
            "update jobs set state = ?, attempts = ?, worker_id = ?, last_worker_id = ?, started_at = ?, lease_expires_at = ?, deadline_at = ?, client_away_ends_at = ?, progress = ?, result = ?, error = ?, updated_at = ?, ended_at = ? where id = ?",
            job.state,
            job.attempts,
            job.workerId,
            job.lastWorkerId,
            job.startedAt,
            job.leaseExpiresAt,
            job.deadlineAt,
            job.clientAwayEndsAt,
            toJson(job.progress),
            toJson(job.result),
            toJson(job.error),
            job.updatedAt,
            job.endedAt,
            job.id,
        );
    }

    async getJob(id: string): Promise<JobRow | null> {
        return this.first("select * from jobs where id = ?", [id], toJob);
    }

    async deleteJob(id: string, at: number): Promise<void> {
        this.sql.exec("update jobs set deleted_at = ? where id = ? and deleted_at is null", at, id);
    }

    async getJobByIdempotencyKey(accountId: string, idempotencyKey: string): Promise<JobRow | null> {
        return this.first("select * from jobs where account_id = ? and idempotency_key = ? and deleted_at is null", [accountId, idempotencyKey], toJob);
    }

    async listQueuedJobs(): Promise<JobRow[]> {
        return this.all("select * from jobs where state = 'queued' order by seq", [], toJob);
    }

    async getActiveJob(workerId: string): Promise<JobRow | null> {
        return this.first("select * from jobs where worker_id = ? and state in ('leased', 'running') order by seq limit 1", [workerId], toJob);
    }

    async listDueJobs(now: number): Promise<JobRow[]> {
        return this.all("select * from jobs where state in ('leased', 'running') and (lease_expires_at <= ? or deadline_at <= ?) order by seq", [now, now], toJob);
    }

    async listClientAwayEnded(now: number): Promise<JobRow[]> {
        return this.all("select * from jobs where state = 'queued' and client_away_ends_at <= ? order by seq", [now], toJob);
    }

    async nextDue(): Promise<number | null> {
        const leases = this.sql.exec<{ due: number | null }>("select min(min(lease_expires_at, coalesce(deadline_at, lease_expires_at))) as due from jobs where state in ('leased', 'running')").one().due;
        const away = this.sql.exec<{ due: number | null }>("select min(client_away_ends_at) as due from jobs where state = 'queued' and client_away_ends_at is not null").one().due;
        return leases === null ? away : away === null ? leases : Math.min(leases, away);
    }

    async listActiveJobs(): Promise<JobRow[]> {
        return this.all("select * from jobs where state in ('leased', 'running') order by seq", [], toJob);
    }

    async listJobs(query: JobQuery): Promise<JobRow[]> {
        const conditions: string[] = ["deleted_at is null"];
        const bindings: SqlStorageValue[] = [];
        if (query.states !== null) {
            conditions.push(`state in (${query.states.map(() => "?").join(", ") || "null"})`);
            bindings.push(...query.states);
        }
        if (query.kind !== null) {
            conditions.push("kind = ?");
            bindings.push(query.kind);
        }
        if (query.model !== null) {
            conditions.push("model = ?");
            bindings.push(query.model);
        }
        for (const tag of query.tags) {
            conditions.push("exists (select 1 from json_each(jobs.tags) where json_each.value = ?)");
            bindings.push(tag);
        }
        // A queued job that a worker gave back keeps that worker as its last, but is no longer its.
        if (query.workerId !== null) {
            conditions.push("last_worker_id = ? and state <> 'queued'");
            bindings.push(query.workerId);
        }
        if (query.accountId !== null) {
            conditions.push("account_id = ?");
            bindings.push(query.accountId);
        }
        if (query.beforeSeq !== null) {
            conditions.push("seq < ?");
            bindings.push(query.beforeSeq);
        }
        return this.all(`select * from jobs where ${conditions.join(" and ")} order by seq desc limit ?`, [...bindings, query.limit], toJob);
    }

    async listJobFilters(): Promise<JobFilters> {
        const rows = this.sql.exec<{ field: string; value: string }>("select field, value from job_filter_values where jobs > 0 order by field, value").toArray();
        const of = (field: string) => rows.filter((row) => row.field === field).map((row) => row.value);
        return { kinds: of("kind"), models: of("model"), tags: of("tag") };
    }

    async countJobs(): Promise<Partial<Record<JobState, number>>> {
        return counts(this.sql.exec<{ state: string; count: number }>("select state, jobs as count from job_counts where jobs > 0").toArray());
    }

    /** By the index of ends, which reads only the jobs that ended since: grouped by state, the planner would read every job. */
    async countEndedSince(since: number): Promise<Partial<Record<JobState, number>>> {
        return counts(this.sql.exec<{ state: string; count: number }>("select state, count(*) as count from jobs indexed by jobs_by_end where ended_at >= ? and deleted_at is null group by state", since).toArray());
    }

    async insertAttempt(attempt: AttemptRow): Promise<void> {
        this.sql.exec(
            "insert into attempts (job_id, number, worker_id, leased_at, ended_at, outcome, error, record) values (?, ?, ?, ?, ?, ?, ?, ?)",
            attempt.jobId,
            attempt.number,
            attempt.workerId,
            attempt.leasedAt,
            attempt.endedAt,
            attempt.outcome,
            toJson(attempt.error),
            toJson(attempt.record),
        );
    }

    async updateAttempt(attempt: AttemptRow): Promise<void> {
        this.sql.exec("update attempts set ended_at = ?, outcome = ?, error = ?, record = ? where job_id = ? and number = ?", attempt.endedAt, attempt.outcome, toJson(attempt.error), toJson(attempt.record), attempt.jobId, attempt.number);
    }

    async deleteAttempt(jobId: string, number: number): Promise<void> {
        this.sql.exec("delete from attempts where job_id = ? and number = ?", jobId, number);
    }

    async getAttempt(jobId: string, number: number): Promise<AttemptRow | null> {
        return this.first("select * from attempts where job_id = ? and number = ?", [jobId, number], toAttempt);
    }

    async listAttempts(jobId: string): Promise<AttemptRow[]> {
        return this.all("select * from attempts where job_id = ? order by number", [jobId], toAttempt);
    }

    async workerStats(): Promise<WorkerStatsRow[]> {
        return this.all(
            "select worker_id, succeeded, failed, lost, case when succeeded > 0 then succeeded_ms * 1.0 / succeeded end as average_ms from worker_tallies where ended > 0",
            [],
            (row) => ({ workerId: text(row.worker_id), succeeded: integer(row.succeeded), failed: integer(row.failed), lost: integer(row.lost), averageMs: row.average_ms === null ? null : Math.round(row.average_ms as number) }),
        );
    }

    async attemptTallies(sinceDay: number | null): Promise<AttemptTallyRow[]> {
        return this.all("select * from attempt_tallies where day >= ? and attempts <> 0 order by day", [sinceDay ?? 0], toAttemptTally);
    }

    async putWorker(worker: WorkerRow): Promise<void> {
        this.sql.exec(
            `insert into workers (id, account_id, connection_id, version, plugins, machine, loaded_files, files_on_disk, cache, downloads_models, serves_page, ready_since, last_seen_at) values (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
             on conflict (id) do update set account_id = excluded.account_id, connection_id = excluded.connection_id, version = excluded.version, plugins = excluded.plugins, machine = excluded.machine,
             loaded_files = excluded.loaded_files, files_on_disk = excluded.files_on_disk, cache = excluded.cache, downloads_models = excluded.downloads_models, serves_page = excluded.serves_page, ready_since = excluded.ready_since, last_seen_at = excluded.last_seen_at`,
            worker.id,
            worker.accountId,
            worker.connectionId,
            worker.version,
            toJson(worker.plugins),
            toJson(worker.machine),
            JSON.stringify(worker.loadedFiles),
            JSON.stringify(worker.filesOnDisk),
            toJson(worker.cache),
            worker.downloadsModels ? 1 : 0,
            worker.servesPage ? 1 : 0,
            worker.readySince,
            worker.lastSeenAt,
        );
    }

    async getWorker(id: string): Promise<WorkerRow | null> {
        return this.first("select * from workers where id = ?", [id], toWorker);
    }

    async listReadyWorkers(): Promise<WorkerRow[]> {
        return this.all("select * from workers where connection_id is not null and plugins is not null and ready_since is not null order by ready_since, id", [], toWorker);
    }

    async listWorkers(): Promise<WorkerRow[]> {
        return this.all("select * from workers order by id", [], toWorker);
    }

    /** Reads every attempt the board holds, which no index finds by worker: a peon is deleted too seldom to keep one. The triggers move the tallies. */
    async moveRuns(from: string, to: string): Promise<void> {
        this.sql.exec("update attempts set worker_id = ? where worker_id = ?", to, from);
        this.sql.exec("update jobs set last_worker_id = ? where last_worker_id = ?", to, from);
        this.sql.exec("delete from workers where id = ?", from);
    }

    async putFile(file: FileRow): Promise<void> {
        // Uploaded again, as when its store lacked it, it came again: its own day starts again (listKeptFiles).
        this.sql.exec("insert into files (sha256, size, added_at) values (?, ?, ?) on conflict (sha256) do update set size = excluded.size, added_at = excluded.added_at", file.sha256, file.size, file.addedAt);
    }

    async missingFiles(hashes: readonly Sha256[]): Promise<Sha256[]> {
        return hashes.filter((sha256) => this.sql.exec("select 1 from files where sha256 = ?", sha256).toArray().length === 0);
    }

    async fileTotals(): Promise<{ files: number; bytes: number }> {
        return this.sql.exec<{ files: number; bytes: number }>("select count(*) as files, coalesce(sum(size), 0) as bytes from files").one();
    }

    async addJobFiles(jobId: string, hashes: readonly Sha256[], role: JobFileRole): Promise<void> {
        for (const sha256 of hashes) this.sql.exec("insert or ignore into job_files (job_id, sha256, role) values (?, ?, ?)", jobId, sha256, role);
    }

    /**
     * Each file's names (DESIGN.md, "Files", "Deleting files"), each with when it runs out, or none while it is open, and
     * the file kept until the last runs out. A name: a job's, for its inputs or outputs, counted from its end, or from
     * `since` if it ended before, and a deleted job's, until it was deleted; a model version's, counted from its removal;
     * and an upload link's, until it expires. Of several that run out last at once, any says why. A file that came while
     * none of those was left, nothing having named it yet or all having run out, as one uploaded again to replay an old
     * job, is kept for a while after it came instead.
     */
    async listKeptFiles(query: KeptFileQuery): Promise<KeptFileRow[]> {
        const { times, since, sha256 } = query;
        const one = (column: string) => (sha256 === null ? "" : `where ${column} = :sha256`);
        const statement = `
            with names (sha256, until, kept_for, open) as (
                select job_files.sha256,
                    case when jobs.deleted_at is null then max(jobs.ended_at, :since) + (case job_files.role when 'input' then :inputs else :outputs end) else jobs.deleted_at end,
                    case when jobs.deleted_at is null then job_files.role else 'deleted' end,
                    jobs.ended_at is null
                from job_files join jobs on jobs.id = job_files.job_id ${one("job_files.sha256")}
                union all
                select json_extract(file.value, '$.sha256'), model_versions.removed_at + :models, 'model', model_versions.removed_at is null
                from model_versions, json_each(model_versions.files) as file ${one("json_extract(file.value, '$.sha256')")}
                union all
                select sha256, expires_at, 'unused', 0 from uploads ${one("sha256")}
            ),
            others (sha256, until, kept_for, open) as (
                select sha256, max(until), kept_for, sum(open) > 0 from names group by sha256
            ),
            kept (sha256, size, kept_until, kept_for, open) as (
                select files.sha256, files.size,
                    case when others.sha256 is null or (others.open = 0 and max(files.added_at, :since) > others.until) then max(files.added_at, :since) + :unused else others.until end,
                    case when others.sha256 is null or (others.open = 0 and max(files.added_at, :since) > others.until) then 'unused' else others.kept_for end,
                    coalesce(others.open, 0)
                from files left join others on others.sha256 = files.sha256 ${one("files.sha256")}
            )
            select sha256, size, kept_until, kept_for, open from kept
            ${query.dueBy === null ? "" : "where open = 0 and kept_until <= :due_by"}
            order by open, kept_until, sha256
            ${query.limit === null ? "" : "limit :limit"}`;
        const named: Record<string, SqlStorageValue> = { since, inputs: times.inputsSeconds * 1000, outputs: times.outputsSeconds * 1000, models: times.modelFilesSeconds * 1000, unused: times.unusedSeconds * 1000 };
        if (sha256 !== null) named.sha256 = sha256;
        if (query.dueBy !== null) named.due_by = query.dueBy;
        if (query.limit !== null) named.limit = query.limit;
        const { text: positional, bindings } = positionally(statement, named);
        return this.all(positional, bindings, (row) => ({ sha256: text(row.sha256), size: integer(row.size), keptUntil: integer(row.open) === 0 ? integer(row.kept_until) : null, keptFor: text(row.kept_for) as KeptFor }));
    }

    async forgetFile(sha256: Sha256, deletedAt: number, keptFor: KeptFor): Promise<FileRow | null> {
        const file = this.first("select * from files where sha256 = ?", [sha256], toFile);
        if (file === null) return null;
        this.sql.exec("delete from files where sha256 = ?", sha256);
        this.sql.exec("insert into deleted_files (sha256, size, deleted_at, kept_for) values (?, ?, ?, ?) on conflict (sha256) do update set size = excluded.size, deleted_at = excluded.deleted_at, kept_for = excluded.kept_for", sha256, file.size, deletedAt, keptFor);
        this.sql.exec("update storage_state set deleted_files = deleted_files + 1, deleted_bytes = deleted_bytes + ?", file.size);
        return file;
    }

    async restoreFile(file: FileRow, deletedAt: number): Promise<void> {
        this.sql.exec("insert into files (sha256, size, added_at) values (?, ?, ?) on conflict (sha256) do nothing", file.sha256, file.size, file.addedAt);
        this.sql.exec("delete from deleted_files where sha256 = ? and deleted_at = ?", file.sha256, deletedAt);
        this.sql.exec("update storage_state set deleted_files = deleted_files - 1, deleted_bytes = deleted_bytes - ?", file.size);
    }

    async deletedFile(sha256: Sha256): Promise<DeletedFileRow | null> {
        return this.first("select * from deleted_files where sha256 = ?", [sha256], toDeletedFile);
    }

    async listDeletedFiles(limit: number): Promise<DeletedFileRow[]> {
        return this.all("select * from deleted_files order by deleted_at desc, sha256 limit ?", [limit], toDeletedFile);
    }

    async pruneDeletedFiles(before: number): Promise<void> {
        this.sql.exec("delete from deleted_files where deleted_at < ?", before);
    }

    async getStorageState(): Promise<StorageStateRow> {
        return this.first("select * from storage_state where id = 1", [], (row) => ({
            since: integer(row.since),
            claimId: text(row.claim_id),
            claimedStore: nullableText(row.claimed_store),
            claimedAt: nullableInteger(row.claimed_at),
            deletedFiles: integer(row.deleted_files),
            deletedBytes: integer(row.deleted_bytes),
            problem: fromNullableJson(row.problem),
            sweepAt: nullableInteger(row.sweep_at),
        }))!;
    }

    async putStorageState(state: StorageStateRow): Promise<void> {
        this.sql.exec(
            "update storage_state set since = ?, claim_id = ?, claimed_store = ?, claimed_at = ?, deleted_files = ?, deleted_bytes = ?, problem = ?, sweep_at = ? where id = 1",
            state.since,
            state.claimId,
            state.claimedStore,
            state.claimedAt,
            state.deletedFiles,
            state.deletedBytes,
            toJson(state.problem),
            state.sweepAt,
        );
    }

    async insertUpload(upload: UploadRow): Promise<void> {
        this.sql.exec(
            "insert into uploads (token_hash, sha256, size, account_id, expires_at, method, object_key, multipart_id, part_bytes) values (?, ?, ?, ?, ?, ?, ?, ?, ?)",
            upload.tokenHash,
            upload.sha256,
            upload.size,
            upload.accountId,
            upload.expiresAt,
            upload.method,
            upload.objectKey,
            upload.multipartId,
            upload.partBytes,
        );
    }

    async getUpload(tokenHash: string): Promise<UploadRow | null> {
        return this.first("select * from uploads where token_hash = ?", [tokenHash], toUpload);
    }

    async deleteUpload(tokenHash: string): Promise<void> {
        this.sql.exec("delete from uploads where token_hash = ?", tokenHash);
    }

    async deleteUploadsExpiredBy(now: number, keepMultipart: boolean): Promise<void> {
        this.sql.exec(`delete from uploads where expires_at <= ? ${keepMultipart ? "and multipart_id is null" : ""}`, now);
    }

    async listExpiredMultipartUploads(now: number, limit: number): Promise<UploadRow[]> {
        return this.all("select * from uploads where multipart_id is not null and expires_at <= ? order by expires_at limit ?", [now, limit], toUpload);
    }

    async nextMultipartExpiry(): Promise<number | null> {
        return this.sql.exec<{ next: number | null }>("select min(expires_at) as next from uploads where multipart_id is not null").one().next;
    }

    async getStoreConfig(): Promise<StoreConfigRow | null> {
        return this.first("select * from file_store where id = 1", [], toStoreConfig);
    }

    async putStoreConfig(config: StoreConfigRow): Promise<void> {
        const { kind, connectedAt, ...rest } = config;
        this.sql.exec(
            `insert into file_store (id, kind, config, connected_at) values (1, ?, ?, ?)
             on conflict (id) do update set kind = excluded.kind, config = excluded.config, connected_at = excluded.connected_at`,
            kind,
            JSON.stringify(rest),
            connectedAt,
        );
    }

    async deleteStoreConfig(): Promise<void> {
        this.sql.exec("delete from file_store");
    }

    async insertStoreAuthorization(authorization: StoreAuthorizationRow): Promise<void> {
        this.sql.exec("insert into store_authorizations (state_hash, kind, redirect_uri, expires_at) values (?, ?, ?, ?)", authorization.stateHash, authorization.kind, authorization.redirectUri, authorization.expiresAt);
    }

    async getStoreAuthorization(stateHash: string, now: number): Promise<StoreAuthorizationRow | null> {
        this.sql.exec("delete from store_authorizations where expires_at <= ?", now);
        return this.first("select * from store_authorizations where state_hash = ?", [stateHash], (row): StoreAuthorizationRow => ({ stateHash: text(row.state_hash), kind: text(row.kind) as AccountStoreKind, redirectUri: text(row.redirect_uri), expiresAt: integer(row.expires_at), outcome: fromNullableJson<StoreSignIn>(row.outcome) }));
    }

    async endStoreAuthorization(stateHash: string, outcome: StoreSignIn): Promise<void> {
        this.sql.exec("update store_authorizations set outcome = ? where state_hash = ?", JSON.stringify(outcome), stateHash);
    }

    async getSettings(): Promise<SettingsRow> {
        const none: SettingsRow = { clientAwaySeconds: null, keepInputsSeconds: null, keepOutputsSeconds: null, keepModelFilesSeconds: null };
        return this.first("select * from settings where id = 1", [], (row) => ({
            clientAwaySeconds: nullableInteger(row.client_away_seconds),
            keepInputsSeconds: nullableInteger(row.keep_inputs_seconds),
            keepOutputsSeconds: nullableInteger(row.keep_outputs_seconds),
            keepModelFilesSeconds: nullableInteger(row.keep_model_files_seconds),
        })) ?? none;
    }

    async putSettings(settings: SettingsRow): Promise<void> {
        this.sql.exec(
            `insert into settings (id, client_away_seconds, keep_inputs_seconds, keep_outputs_seconds, keep_model_files_seconds) values (1, ?, ?, ?, ?)
             on conflict (id) do update set client_away_seconds = excluded.client_away_seconds, keep_inputs_seconds = excluded.keep_inputs_seconds, keep_outputs_seconds = excluded.keep_outputs_seconds, keep_model_files_seconds = excluded.keep_model_files_seconds`,
            settings.clientAwaySeconds,
            settings.keepInputsSeconds,
            settings.keepOutputsSeconds,
            settings.keepModelFilesSeconds,
        );
    }

    async putModel(model: ModelRow): Promise<void> {
        this.sql.exec(
            "insert into models (name, current, created_at, updated_at) values (?, ?, ?, ?) on conflict (name) do update set current = excluded.current, created_at = excluded.created_at, updated_at = excluded.updated_at, removed_at = null",
            model.name,
            model.current,
            model.createdAt,
            model.updatedAt,
        );
    }

    async getModel(name: string): Promise<ModelRow | null> {
        return this.first("select * from models where name = ? and removed_at is null", [name], toModel);
    }

    async listModels(): Promise<ModelRow[]> {
        return this.all("select * from models where removed_at is null order by name", [], toModel);
    }

    async insertModelVersion(version: ModelVersionRow): Promise<void> {
        this.sql.exec(
            "insert into model_versions (name, version, plugin, plugin_version, kinds, files, requirements, licence, defaults, source, account_id, key_id, created_at) values (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
            version.name,
            version.version,
            version.plugin,
            version.pluginVersion,
            JSON.stringify(version.kinds),
            JSON.stringify(version.files),
            JSON.stringify(version.requirements),
            version.licence,
            JSON.stringify(version.defaults),
            version.source,
            version.accountId,
            version.keyId,
            version.createdAt,
        );
    }

    async getModelVersion(name: string, version: number): Promise<ModelVersionRow | null> {
        return this.first("select * from model_versions where name = ? and version = ? and removed_at is null", [name, version], toModelVersion);
    }

    async listModelVersions(name: string | null): Promise<ModelVersionRow[]> {
        if (name === null) return this.all("select * from model_versions where removed_at is null order by name, version desc", [], toModelVersion);
        return this.all("select * from model_versions where name = ? and removed_at is null order by version desc", [name], toModelVersion);
    }

    async latestModelVersion(name: string): Promise<number> {
        return this.sql.exec<{ latest: number | null }>("select max(version) as latest from model_versions where name = ?", name).one().latest ?? 0;
    }

    async modelVersionRemovedAt(name: string, version: number): Promise<number | null> {
        return this.sql.exec<{ removed_at: number | null }>("select removed_at from model_versions where name = ? and version = ?", name, version).toArray()[0]?.removed_at ?? null;
    }

    async removeModelVersion(name: string, version: number, at: number): Promise<void> {
        this.sql.exec("update model_versions set removed_at = ? where name = ? and version = ? and removed_at is null", at, name, version);
    }

    async removeModel(name: string, at: number): Promise<void> {
        this.sql.exec("update model_versions set removed_at = ? where name = ? and removed_at is null", at, name);
        this.sql.exec("update models set removed_at = ? where name = ? and removed_at is null", at, name);
    }

    async countOpenJobsWith(name: string, version: number | null): Promise<number> {
        return this.sql.exec<{ count: number }>(
            "select count(*) as count from jobs where state in ('queued', 'leased', 'running') and json_extract(model_version, '$.name') = ? and (? is null or json_extract(model_version, '$.version') = ?)",
            name,
            version,
            version,
        ).one().count;
    }
}

/** Turns `:name` parameters into `?`, in the order they come, since a Durable Object's SQLite binds by position alone. */
function positionally(statement: string, named: Record<string, SqlStorageValue>): { text: string; bindings: SqlStorageValue[] } {
    const bindings: SqlStorageValue[] = [];
    const text = statement.replace(/:([a-z_0-9]+)/g, (_, name: string) => {
        if (!(name in named)) throw new Error(`No value for :${name}.`);
        bindings.push(named[name]!);
        return "?";
    });
    return { text, bindings };
}

/**
 * The files each job of a board made before files were deleted names, from its todos and its result: its input
 * documents and files, and its output documents and files (CONTEXT.md, decision 61).
 */
function nameJobFiles(sql: SqlStorage): void {
    sql.exec(`insert or ignore into job_files (job_id, sha256, role)
        select jobs.id, json_extract(todo.value, '$.input.sha256'), 'input' from jobs, json_each(jobs.todos) as todo where json_extract(todo.value, '$.input.sha256') is not null
        union select jobs.id, file.value, 'input' from jobs, json_each(jobs.todos) as todo, json_each(todo.value, '$.files') as file
        union select jobs.id, json_extract(todo.value, '$.output.sha256'), 'output' from jobs, json_each(jobs.result, '$.todos') as todo where jobs.result is not null and json_extract(todo.value, '$.output.sha256') is not null
        union select jobs.id, file.value, 'output' from jobs, json_each(jobs.result, '$.todos') as todo, json_each(todo.value, '$.files') as file where jobs.result is not null`);
}

function toFile(row: Row): FileRow {
    return { sha256: text(row.sha256), size: integer(row.size), addedAt: integer(row.added_at) };
}

function toDeletedFile(row: Row): DeletedFileRow {
    return { sha256: text(row.sha256), size: integer(row.size), deletedAt: integer(row.deleted_at), keptFor: text(row.kept_for) as KeptFor };
}

function toStoreConfig(row: Row): StoreConfigRow {
    return { ...fromJson<object>(row.config), kind: text(row.kind), connectedAt: integer(row.connected_at) } as StoreConfigRow;
}

function toModel(row: Row): ModelRow {
    return { name: text(row.name), current: integer(row.current), createdAt: integer(row.created_at), updatedAt: integer(row.updated_at) };
}

function toModelVersion(row: Row): ModelVersionRow {
    return {
        name: text(row.name),
        version: integer(row.version),
        plugin: text(row.plugin),
        pluginVersion: nullableText(row.plugin_version),
        kinds: fromJson(row.kinds),
        files: fromJson(row.files),
        requirements: fromJson(row.requirements),
        licence: nullableText(row.licence),
        defaults: fromJson(row.defaults),
        source: nullableText(row.source),
        accountId: nullableText(row.account_id),
        keyId: nullableText(row.key_id),
        createdAt: integer(row.created_at),
    };
}

function counts(rows: { state: string; count: number }[]): Partial<Record<JobState, number>> {
    return Object.fromEntries(rows.map((row) => [row.state, row.count]));
}

/**
 * Moves the jobs of a table made before todos to the todos of today: each job's input files become those of its one todo,
 * and its result's files those of its one result. The board no longer keeps a job's input and output, nor the seed and
 * settings a record held, which could repeat the input: they go. A job still open can't run without its input, so it is
 * cancelled, to be posted again.
 */
function moveToTodos(sql: SqlStorage, now: number): void {
    const error = JSON.stringify({ code: "outdated", message: "Posted before jobs had todos, when the board kept a job's input, which it no longer does: post it again.", retryable: false });
    const open = "state in ('queued', 'leased', 'running')";
    sql.exec("alter table jobs add column todos text not null default '[]'");
    sql.exec("update jobs set todos = json_array(json_object('input', null, 'files', json(files)))");
    sql.exec("update jobs set result = json_object('todos', json_array(json_object('output', null, 'files', json(coalesce(json_extract(result, '$.files'), '[]')), 'error', null))) where result is not null");
    sql.exec("update attempts set record = json_remove(record, '$.seed', '$.parameters') where record is not null");
    sql.exec(`update attempts set outcome = 'cancelled', ended_at = ?, error = ? where outcome is null and job_id in (select id from jobs where ${open})`, now, error);
    sql.exec(`update jobs set state = 'cancelled', worker_id = null, lease_expires_at = null, deadline_at = null, client_away_ends_at = null, progress = null, error = ?, updated_at = ?, ended_at = ? where ${open}`, error, now, now);
    dropColumns(sql, "jobs", ["input", "files"]);
}

function toJob(row: Row): JobRow {
    return {
        id: text(row.id),
        seq: integer(row.seq),
        poolId: text(row.pool_id),
        accountId: text(row.account_id),
        keyId: text(row.key_id),
        kind: text(row.kind),
        todos: fromJson(row.todos),
        model: nullableText(row.model),
        modelVersion: fromNullableJson(row.model_version),
        requirements: fromJson(row.requirements),
        priority: fromJson(row.priority),
        timeoutSeconds: nullableInteger(row.timeout_seconds),
        maxAttempts: integer(row.max_attempts),
        idempotencyKey: nullableText(row.idempotency_key),
        tags: fromJson(row.tags),
        clientAwaySeconds: nullableInteger(row.client_away_seconds),
        clientAwayEndsAt: nullableInteger(row.client_away_ends_at),
        state: text(row.state) as JobRow["state"],
        attempts: integer(row.attempts),
        workerId: nullableText(row.worker_id),
        lastWorkerId: nullableText(row.last_worker_id),
        startedAt: nullableInteger(row.started_at),
        leaseExpiresAt: nullableInteger(row.lease_expires_at),
        deadlineAt: nullableInteger(row.deadline_at),
        progress: fromNullableJson(row.progress),
        result: fromNullableJson(row.result),
        error: fromNullableJson(row.error),
        createdAt: integer(row.created_at),
        updatedAt: integer(row.updated_at),
        endedAt: nullableInteger(row.ended_at),
        deletedAt: nullableInteger(row.deleted_at),
    };
}

function toAttempt(row: Row): AttemptRow {
    return {
        jobId: text(row.job_id),
        number: integer(row.number),
        workerId: text(row.worker_id),
        leasedAt: integer(row.leased_at),
        endedAt: nullableInteger(row.ended_at),
        outcome: nullableText(row.outcome) as AttemptRow["outcome"],
        error: fromNullableJson(row.error),
        record: fromNullableJson(row.record),
    };
}

function toAttemptTally(row: Row): AttemptTallyRow {
    const model = text(row.model);
    return {
        day: integer(row.day),
        kind: text(row.kind),
        model: model === "" ? null : { name: model, version: integer(row.model_version) },
        keyId: text(row.key_id),
        worker: text(row.worker_id),
        outcome: text(row.outcome) as AttemptTallyRow["outcome"],
        attempts: integer(row.attempts),
        todos: integer(row.todos),
        ms: integer(row.ms),
    };
}

function toWorker(row: Row): WorkerRow {
    return {
        id: text(row.id),
        accountId: text(row.account_id),
        connectionId: nullableText(row.connection_id),
        version: nullableText(row.version),
        plugins: fromNullableJson(row.plugins),
        machine: fromNullableJson(row.machine),
        loadedFiles: fromJson(row.loaded_files),
        filesOnDisk: fromJson(row.files_on_disk),
        cache: fromNullableJson(row.cache),
        downloadsModels: integer(row.downloads_models) !== 0,
        servesPage: integer(row.serves_page) !== 0,
        readySince: nullableInteger(row.ready_since),
        lastSeenAt: integer(row.last_seen_at),
    };
}

function toUpload(row: Row): UploadRow {
    return {
        tokenHash: text(row.token_hash),
        sha256: text(row.sha256),
        size: integer(row.size),
        accountId: nullableText(row.account_id),
        expiresAt: integer(row.expires_at),
        method: text(row.method) as UploadRow["method"],
        objectKey: text(row.object_key),
        multipartId: nullableText(row.multipart_id),
        partBytes: nullableInteger(row.part_bytes),
    };
}
