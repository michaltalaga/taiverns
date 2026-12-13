// What the SQLite stores share: reading rows, and turning columns into values.

export type Row = Record<string, SqlStorageValue>;

export abstract class SqliteTable {
    constructor(protected readonly sql: SqlStorage) {}

    protected first<T>(query: string, bindings: SqlStorageValue[], map: (row: Row) => T): T | null {
        const rows = this.sql.exec<Row>(query, ...bindings).toArray();
        return rows.length === 0 ? null : map(rows[0]!);
    }

    protected all<T>(query: string, bindings: SqlStorageValue[], map: (row: Row) => T): T[] {
        return this.sql.exec<Row>(query, ...bindings).toArray().map(map);
    }
}

/** Adds the columns a table lacks: a table made by an older version of the schema gets them, empty. */
export function addMissingColumns(sql: SqlStorage, table: string, columns: Record<string, string>): void {
    const present = new Set(sql.exec<{ name: string }>(`select name from pragma_table_info('${table}')`).toArray().map((row) => row.name));
    for (const [name, definition] of Object.entries(columns)) if (!present.has(name)) sql.exec(`alter table ${table} add column ${name} ${definition}`);
}

/** Whether the database has the table yet: one new to the schema does not, before the schema is run. */
export function hasTable(sql: SqlStorage, table: string): boolean {
    return sql.exec("select name from sqlite_master where type = 'table' and name = ?", table).toArray().length > 0;
}

export function hasColumn(sql: SqlStorage, table: string, column: string): boolean {
    return sql.exec<{ name: string }>(`select name from pragma_table_info('${table}')`).toArray().some((row) => row.name === column);
}

/** Drops the columns a table still has from an older version of the schema. */
export function dropColumns(sql: SqlStorage, table: string, columns: string[]): void {
    const present = new Set(sql.exec<{ name: string }>(`select name from pragma_table_info('${table}')`).toArray().map((row) => row.name));
    for (const name of columns) if (present.has(name)) sql.exec(`alter table ${table} drop column ${name}`);
}

export const text = (value: SqlStorageValue | undefined) => value as string;
export const nullableText = (value: SqlStorageValue | undefined) => value as string | null;
export const integer = (value: SqlStorageValue | undefined) => value as number;
export const nullableInteger = (value: SqlStorageValue | undefined) => value as number | null;

export function toJson(value: unknown): string | null {
    return value === null ? null : JSON.stringify(value);
}

export function fromJson<T>(value: SqlStorageValue | undefined): T {
    return JSON.parse(value as string) as T;
}

export function fromNullableJson<T>(value: SqlStorageValue | undefined): T | null {
    return value === null ? null : fromJson<T>(value);
}
