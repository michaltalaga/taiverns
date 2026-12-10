// Which jobs each client's connection follows, and which of them it serves the files of, in the pool's Durable Object's
// SQLite database. A hibernating WebSocket keeps only a small attachment of its own, too small for the hundreds of jobs
// one client may follow, so they are kept here, by the connection's id, until the connection closes or the job ends.
// A connection that went without a close, as when the object started again, leaves rows behind: the pool's object
// drops them once it finds no socket for them (pool-object.ts).

import { integer, type Row, SqliteTable, text } from "./sqlite";

const schema = `
create table if not exists follows (
    connection_id text not null,
    job_id text not null,
    serving integer not null,
    primary key (connection_id, job_id)
);
create index if not exists follows_by_job on follows(job_id);
`;

export class SqliteFollows extends SqliteTable {
    constructor(sql: SqlStorage) {
        super(sql);
        sql.exec(schema);
    }

    /** The connection follows the job, serving it or not, in place of how it followed it before. */
    put(connectionId: string, jobId: string, serving: boolean): void {
        this.sql.exec("insert into follows (connection_id, job_id, serving) values (?, ?, ?) on conflict (connection_id, job_id) do update set serving = excluded.serving", connectionId, jobId, serving ? 1 : 0);
    }

    /** Whether the connection follows the job serving it. */
    serves(connectionId: string, jobId: string): boolean {
        return this.first("select serving from follows where connection_id = ? and job_id = ?", [connectionId, jobId], (row) => integer(row.serving) === 1) ?? false;
    }

    /** The connection no longer follows these jobs; returns those it served. */
    remove(connectionId: string, jobIds: readonly string[]): string[] {
        const served: string[] = [];
        for (const jobId of jobIds) {
            if (this.serves(connectionId, jobId)) served.push(jobId);
            this.sql.exec("delete from follows where connection_id = ? and job_id = ?", connectionId, jobId);
        }
        return served;
    }

    /** The connection follows nothing any more; returns the jobs it served. */
    drop(connectionId: string): string[] {
        const served = this.all("select job_id from follows where connection_id = ? and serving = 1", [connectionId], jobIdOf);
        this.sql.exec("delete from follows where connection_id = ?", connectionId);
        return served;
    }

    /** The connections that follow the job; with `servingOnly`, those that serve it. */
    connections(jobId: string, servingOnly: boolean): string[] {
        return this.all(`select connection_id from follows where job_id = ?${servingOnly ? " and serving = 1" : ""}`, [jobId], (row) => text(row.connection_id));
    }

    /** The job ended: no connection follows it any more. */
    forget(jobId: string): void {
        this.sql.exec("delete from follows where job_id = ?", jobId);
    }
}

const jobIdOf = (row: Row) => text(row.job_id);
