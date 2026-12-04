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
