// A pool's board's storage in its Durable Object's SQLite database. The calls are synchronous; the methods are async
// only to fit the BoardStore interface.

import type { JobState, Sha256 } from "@taiverns/shared";
import type { AttemptRow, BoardStore, FileRow, JobQuery, JobRow, ModelRow, ModelVersionRow, SettingsRow, StoreConfigRow, UploadRow, WorkerRow, WorkerStatsRow } from "./board-store";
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
    lease_expires_at integer,
    deadline_at integer,
    progress text,
    result text,
    error text,
    created_at integer not null,
    updated_at integer not null,
    ended_at integer
);
create unique index if not exists jobs_by_idempotency_key on jobs(account_id, idempotency_key) where idempotency_key is not null;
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
    client_away_seconds integer
);
create table if not exists file_store (
    id integer primary key check (id = 1),
    endpoint text not null,
    bucket text not null,
    access_key_id text not null,
    secret_access_key text not null,
    region text not null,
    connected_at integer not null
);
create table if not exists models (
    name text primary key,
    current integer not null,
    created_at integer not null,
    updated_at integer not null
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
    primary key (name, version)
);
`;

export class SqliteBoardStore extends SqliteTable implements BoardStore {
    constructor(sql: SqlStorage) {
        super(sql);
        sql.exec(schema);
        // Tables made before models came (DESIGN.md, plan, step 2).
        addMissingColumns(sql, "jobs", { model_version: "text" });
        addMissingColumns(sql, "workers", { loaded_files: "text not null default '[]'", files_on_disk: "text not null default '[]'", cache: "text" });
        dropColumns(sql, "workers", ["loaded_model", "models_on_disk"]);
        // Tables made before a peon could leave its models to a person's yes.
        addMissingColumns(sql, "workers", { downloads_models: "integer not null default 1" });
        // Tables made before a job waited for its client only so long. Their jobs start the time when the board next sees them wait.
        addMissingColumns(sql, "jobs", { client_away_seconds: "integer", client_away_ends_at: "integer" });
        sql.exec("create index if not exists jobs_by_client_away on jobs(client_away_ends_at) where state = 'queued' and client_away_ends_at is not null");
        // Tables made before jobs had tags: theirs have none.
        addMissingColumns(sql, "jobs", { tags: "text not null default '[]'" });
        addMissingColumns(sql, "uploads", { method: "text not null default 'single'", object_key: "text not null default ''", multipart_id: "text", part_bytes: "integer" });
        // Tables made before jobs had todos, when the board kept a job's input and result (CONTEXT.md, decision 55).
        if (hasColumn(sql, "jobs", "input")) moveToTodos(sql, Date.now());
    }

    async insertJob(job: Omit<JobRow, "seq">): Promise<JobRow> {
        this.sql.exec(
            `insert into jobs (id, pool_id, account_id, key_id, kind, todos, model, model_version, requirements, priority, timeout_seconds, max_attempts, idempotency_key, tags, client_away_seconds, client_away_ends_at, state, attempts, worker_id, lease_expires_at, deadline_at, progress, result, error, created_at, updated_at, ended_at)
             values (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`,
            job.id, job.poolId, job.accountId, job.keyId, job.kind, JSON.stringify(job.todos), job.model, toJson(job.modelVersion), JSON.stringify(job.requirements), JSON.stringify(job.priority), job.timeoutSeconds, job.maxAttempts, job.idempotencyKey, JSON.stringify(job.tags), job.clientAwaySeconds, job.clientAwayEndsAt,
            job.state, job.attempts, job.workerId, job.leaseExpiresAt, job.deadlineAt, toJson(job.progress), toJson(job.result), toJson(job.error), job.createdAt, job.updatedAt, job.endedAt,
        );
        const stored = await this.getJob(job.id);
        if (stored === null) throw new Error(`The job ${job.id} wasn't stored.`);
        return stored;
    }

    async updateJob(job: JobRow): Promise<void> {
        this.sql.exec(
            "update jobs set state = ?, attempts = ?, worker_id = ?, lease_expires_at = ?, deadline_at = ?, client_away_ends_at = ?, progress = ?, result = ?, error = ?, updated_at = ?, ended_at = ? where id = ?",
            job.state, job.attempts, job.workerId, job.leaseExpiresAt, job.deadlineAt, job.clientAwayEndsAt, toJson(job.progress), toJson(job.result), toJson(job.error), job.updatedAt, job.endedAt, job.id,
        );
    }

    async getJob(id: string): Promise<JobRow | null> {
        return this.first("select * from jobs where id = ?", [id], toJob);
    }

    async getJobByIdempotencyKey(accountId: string, idempotencyKey: string): Promise<JobRow | null> {
        return this.first("select * from jobs where account_id = ? and idempotency_key = ?", [accountId, idempotencyKey], toJob);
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
        const conditions: string[] = [];
        const bindings: SqlStorageValue[] = [];
        if (query.states !== null) {
            conditions.push(`state in (${query.states.map(() => "?").join(", ") || "null"})`);
            bindings.push(...query.states);
        }
        for (const tag of query.tags) {
            conditions.push("exists (select 1 from json_each(jobs.tags) where json_each.value = ?)");
            bindings.push(tag);
        }
        if (query.accountId !== null) {
            conditions.push("account_id = ?");
            bindings.push(query.accountId);
        }
        if (query.beforeSeq !== null) {
            conditions.push("seq < ?");
            bindings.push(query.beforeSeq);
        }
        const where = conditions.length === 0 ? "" : `where ${conditions.join(" and ")}`;
        return this.all(`select * from jobs ${where} order by seq desc limit ?`, [...bindings, query.limit], toJob);
    }

    async countJobs(): Promise<Partial<Record<JobState, number>>> {
        return counts(this.sql.exec<{ state: string; count: number }>("select state, count(*) as count from jobs group by state").toArray());
    }

    async countEndedSince(since: number): Promise<Partial<Record<JobState, number>>> {
        return counts(this.sql.exec<{ state: string; count: number }>("select state, count(*) as count from jobs where ended_at >= ? group by state", since).toArray());
    }

    async insertAttempt(attempt: AttemptRow): Promise<void> {
        this.sql.exec(
            "insert into attempts (job_id, number, worker_id, leased_at, ended_at, outcome, error, record) values (?, ?, ?, ?, ?, ?, ?, ?)",
            attempt.jobId, attempt.number, attempt.workerId, attempt.leasedAt, attempt.endedAt, attempt.outcome, toJson(attempt.error), toJson(attempt.record),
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
            `select worker_id, sum(outcome = 'succeeded') as succeeded, sum(outcome = 'failed') as failed, sum(outcome in ('lost', 'timedOut')) as lost,
             avg(case when outcome = 'succeeded' then ended_at - leased_at end) as average_ms
             from attempts where outcome is not null group by worker_id`,
            [],
            (row) => ({ workerId: text(row.worker_id), succeeded: integer(row.succeeded), failed: integer(row.failed), lost: integer(row.lost), averageMs: row.average_ms === null ? null : Math.round(row.average_ms as number) }),
        );
    }

    async putWorker(worker: WorkerRow): Promise<void> {
        this.sql.exec(
            `insert into workers (id, account_id, connection_id, version, plugins, machine, loaded_files, files_on_disk, cache, downloads_models, ready_since, last_seen_at) values (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
             on conflict (id) do update set account_id = excluded.account_id, connection_id = excluded.connection_id, version = excluded.version, plugins = excluded.plugins, machine = excluded.machine,
             loaded_files = excluded.loaded_files, files_on_disk = excluded.files_on_disk, cache = excluded.cache, downloads_models = excluded.downloads_models, ready_since = excluded.ready_since, last_seen_at = excluded.last_seen_at`,
            worker.id, worker.accountId, worker.connectionId, worker.version, toJson(worker.plugins), toJson(worker.machine), JSON.stringify(worker.loadedFiles), JSON.stringify(worker.filesOnDisk), toJson(worker.cache), worker.downloadsModels ? 1 : 0, worker.readySince, worker.lastSeenAt,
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

    async putFile(file: FileRow): Promise<void> {
        this.sql.exec("insert into files (sha256, size, added_at) values (?, ?, ?) on conflict (sha256) do nothing", file.sha256, file.size, file.addedAt);
    }

    async missingFiles(hashes: readonly Sha256[]): Promise<Sha256[]> {
        return hashes.filter((sha256) => this.sql.exec("select 1 from files where sha256 = ?", sha256).toArray().length === 0);
    }

    async insertUpload(upload: UploadRow): Promise<void> {
        this.sql.exec(
            "insert into uploads (token_hash, sha256, size, account_id, expires_at, method, object_key, multipart_id, part_bytes) values (?, ?, ?, ?, ?, ?, ?, ?, ?)",
            upload.tokenHash, upload.sha256, upload.size, upload.accountId, upload.expiresAt, upload.method, upload.objectKey, upload.multipartId, upload.partBytes,
        );
    }

    async getUpload(tokenHash: string): Promise<UploadRow | null> {
        return this.first("select * from uploads where token_hash = ?", [tokenHash], toUpload);
    }

    async deleteUpload(tokenHash: string): Promise<void> {
        this.sql.exec("delete from uploads where token_hash = ?", tokenHash);
    }

    async deleteUploadsExpiredBy(now: number): Promise<void> {
        this.sql.exec("delete from uploads where expires_at <= ?", now);
    }

    async getStoreConfig(): Promise<StoreConfigRow | null> {
        return this.first("select * from file_store where id = 1", [], toStoreConfig);
    }

    async putStoreConfig(config: StoreConfigRow): Promise<void> {
        this.sql.exec(
            `insert into file_store (id, endpoint, bucket, access_key_id, secret_access_key, region, connected_at) values (1, ?, ?, ?, ?, ?, ?)
             on conflict (id) do update set endpoint = excluded.endpoint, bucket = excluded.bucket, access_key_id = excluded.access_key_id, secret_access_key = excluded.secret_access_key, region = excluded.region, connected_at = excluded.connected_at`,
            config.endpoint, config.bucket, config.accessKeyId, config.secretAccessKey, config.region, config.connectedAt,
        );
    }

    async deleteStoreConfig(): Promise<void> {
        this.sql.exec("delete from file_store");
    }

    async getSettings(): Promise<SettingsRow> {
        return this.first("select * from settings where id = 1", [], (row) => ({ clientAwaySeconds: nullableInteger(row.client_away_seconds) })) ?? { clientAwaySeconds: null };
    }

    async putSettings(settings: SettingsRow): Promise<void> {
        this.sql.exec("insert into settings (id, client_away_seconds) values (1, ?) on conflict (id) do update set client_away_seconds = excluded.client_away_seconds", settings.clientAwaySeconds);
    }

    async putModel(model: ModelRow): Promise<void> {
        this.sql.exec(
            "insert into models (name, current, created_at, updated_at) values (?, ?, ?, ?) on conflict (name) do update set current = excluded.current, updated_at = excluded.updated_at",
            model.name, model.current, model.createdAt, model.updatedAt,
        );
    }

    async getModel(name: string): Promise<ModelRow | null> {
        return this.first("select * from models where name = ?", [name], toModel);
    }

    async listModels(): Promise<ModelRow[]> {
        return this.all("select * from models order by name", [], toModel);
    }

    async insertModelVersion(version: ModelVersionRow): Promise<void> {
        this.sql.exec(
            "insert into model_versions (name, version, plugin, plugin_version, kinds, files, requirements, licence, defaults, source, account_id, key_id, created_at) values (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
            version.name, version.version, version.plugin, version.pluginVersion, JSON.stringify(version.kinds), JSON.stringify(version.files), JSON.stringify(version.requirements), version.licence, JSON.stringify(version.defaults), version.source, version.accountId, version.keyId, version.createdAt,
        );
    }

    async getModelVersion(name: string, version: number): Promise<ModelVersionRow | null> {
        return this.first("select * from model_versions where name = ? and version = ?", [name, version], toModelVersion);
    }

    async listModelVersions(name: string | null): Promise<ModelVersionRow[]> {
        if (name === null) return this.all("select * from model_versions order by name, version desc", [], toModelVersion);
        return this.all("select * from model_versions where name = ? order by version desc", [name], toModelVersion);
    }
}

function toStoreConfig(row: Row): StoreConfigRow {
    return { endpoint: text(row.endpoint), bucket: text(row.bucket), accessKeyId: text(row.access_key_id), secretAccessKey: text(row.secret_access_key), region: text(row.region), connectedAt: integer(row.connected_at) };
}

function toModel(row: Row): ModelRow {
    return { name: text(row.name), current: integer(row.current), createdAt: integer(row.created_at), updatedAt: integer(row.updated_at) };
}

function toModelVersion(row: Row): ModelVersionRow {
    return {
        name: text(row.name), version: integer(row.version), plugin: text(row.plugin), pluginVersion: nullableText(row.plugin_version), kinds: fromJson(row.kinds), files: fromJson(row.files), requirements: fromJson(row.requirements),
        licence: nullableText(row.licence), defaults: fromJson(row.defaults), source: nullableText(row.source), accountId: nullableText(row.account_id), keyId: nullableText(row.key_id), createdAt: integer(row.created_at),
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
        id: text(row.id), seq: integer(row.seq), poolId: text(row.pool_id), accountId: text(row.account_id), keyId: text(row.key_id), kind: text(row.kind), todos: fromJson(row.todos), model: nullableText(row.model), modelVersion: fromNullableJson(row.model_version),
        requirements: fromJson(row.requirements), priority: fromJson(row.priority), timeoutSeconds: nullableInteger(row.timeout_seconds), maxAttempts: integer(row.max_attempts), idempotencyKey: nullableText(row.idempotency_key), tags: fromJson(row.tags),
        clientAwaySeconds: nullableInteger(row.client_away_seconds), clientAwayEndsAt: nullableInteger(row.client_away_ends_at),
        state: text(row.state) as JobRow["state"], attempts: integer(row.attempts), workerId: nullableText(row.worker_id), leaseExpiresAt: nullableInteger(row.lease_expires_at), deadlineAt: nullableInteger(row.deadline_at),
        progress: fromNullableJson(row.progress), result: fromNullableJson(row.result), error: fromNullableJson(row.error), createdAt: integer(row.created_at), updatedAt: integer(row.updated_at), endedAt: nullableInteger(row.ended_at),
    };
}

function toAttempt(row: Row): AttemptRow {
    return {
        jobId: text(row.job_id), number: integer(row.number), workerId: text(row.worker_id), leasedAt: integer(row.leased_at), endedAt: nullableInteger(row.ended_at), outcome: nullableText(row.outcome) as AttemptRow["outcome"],
        error: fromNullableJson(row.error), record: fromNullableJson(row.record),
    };
}

function toWorker(row: Row): WorkerRow {
    return {
        id: text(row.id), accountId: text(row.account_id), connectionId: nullableText(row.connection_id), version: nullableText(row.version), plugins: fromNullableJson(row.plugins), machine: fromNullableJson(row.machine),
        loadedFiles: fromJson(row.loaded_files), filesOnDisk: fromJson(row.files_on_disk), cache: fromNullableJson(row.cache), downloadsModels: integer(row.downloads_models) !== 0, readySince: nullableInteger(row.ready_since), lastSeenAt: integer(row.last_seen_at),
    };
}

function toUpload(row: Row): UploadRow {
    return {
        tokenHash: text(row.token_hash), sha256: text(row.sha256), size: integer(row.size), accountId: nullableText(row.account_id), expiresAt: integer(row.expires_at), method: text(row.method) as UploadRow["method"], objectKey: text(row.object_key),
        multipartId: nullableText(row.multipart_id), partBytes: nullableInteger(row.part_bytes),
    };
}
