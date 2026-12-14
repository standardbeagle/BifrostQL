import { assertGraphqlName } from './graphql-identifiers';

/** The four mutation operations supported by BifrostQL. */
export type MutationType = 'insert' | 'update' | 'upsert' | 'delete';

function capitalize(s: string): string {
  return s.charAt(0).toUpperCase() + s.slice(1);
}

/**
 * Build a GraphQL mutation string for a BifrostQL table.
 *
 * @param table - The database table name.
 * @param type - The mutation operation type.
 * @returns A parameterized GraphQL mutation string with a `$detail` variable.
 *
 * @example
 * ```ts
 * buildMutation('users', 'insert');
 * // => 'mutation Insert($detail: Insert_users) { users(insert: $detail) }'
 * ```
 */
export function buildMutation(table: string, type: MutationType): string {
  assertGraphqlName(table, 'table');
  const label = capitalize(type);
  return `mutation ${label}($detail: ${label}_${table}) { ${table}(${type}: $detail) }`;
}

/**
 * Build an insert mutation string for a BifrostQL table.
 * Shorthand for `buildMutation(table, 'insert')`.
 *
 * @param table - The database table name.
 */
export function buildInsertMutation(table: string): string {
  return buildMutation(table, 'insert');
}

/**
 * Build the insert of a row with its files: the
 * `<table>(insertWithFiles: <table>_insert_with_files)` field, offered on a
 * table with a file column. `$detail` is the row, with each file column's value
 * from `fileContent(file)`; the reply is the new row's key, as an insert's is.
 * The caller needs create on the table, not update.
 *
 * @param table - The table's GraphQL name.
 *
 * @example
 * ```ts
 * buildInsertWithFilesMutation('invoice_attachments');
 * // => 'mutation InsertWithFiles($detail: invoice_attachments_insert_with_files) { invoice_attachments(insertWithFiles: $detail) }'
 * ```
 */
export function buildInsertWithFilesMutation(table: string): string {
  assertGraphqlName(table, 'table');
  return `mutation InsertWithFiles($detail: ${table}_insert_with_files) { ${table}(insertWithFiles: $detail) }`;
}

/**
 * Build an update mutation string for a BifrostQL table.
 * Shorthand for `buildMutation(table, 'update')`.
 *
 * @param table - The database table name.
 */
export function buildUpdateMutation(table: string): string {
  return buildMutation(table, 'update');
}

/**
 * Build an upsert mutation string for a BifrostQL table.
 * Shorthand for `buildMutation(table, 'upsert')`.
 *
 * @param table - The database table name.
 */
export function buildUpsertMutation(table: string): string {
  return buildMutation(table, 'upsert');
}

/**
 * Build a delete mutation string for a BifrostQL table.
 * Shorthand for `buildMutation(table, 'delete')`.
 *
 * @param table - The database table name.
 */
export function buildDeleteMutation(table: string): string {
  return buildMutation(table, 'delete');
}

/**
 * Build the mutation for a table's server-side `<table>_batch` field: every
 * action in `$actions` runs in one transaction, and the field replies with the
 * affected-row count.
 *
 * @param table - The database table name.
 *
 * @example
 * ```ts
 * buildBatchMutation('users');
 * // => 'mutation Batch($actions: [batch_users!]!) { users_batch(actions: $actions) }'
 * ```
 */
export function buildBatchMutation(table: string): string {
  assertGraphqlName(table, 'table');
  return `mutation Batch($actions: [batch_${table}!]!) { ${table}_batch(actions: $actions) }`;
}

/** One row of a {@link DeltaDocument}: column names to wire-ready values. */
export type DeltaRow = Record<string, unknown>;

/**
 * The server's collection-diff save shape (`<table>_delta`): three optional
 * lists that apply in inserted → updated → deleted order inside one
 * transaction. A failure anywhere applies nothing.
 *
 * Values travel as given. Carry BigInt and Decimal key values as decimal
 * strings, so a key above 2^53 reaches the row it was read from.
 */
export interface DeltaDocument {
  /** Rows to insert. */
  inserted?: DeltaRow[];
  /** Rows to update: every primary-key column plus the columns to set. */
  updated?: DeltaRow[];
  /** Rows to delete: every primary-key column. Other columns are dropped. */
  deleted?: DeltaRow[];
}

/**
 * Build the mutation for a table's collection-diff save: the
 * `<table>(delta: <table>_delta)` field, which replies with the affected-row
 * count. Send it with {@link buildDeltaVariables}.
 *
 * Unlike `<table>_batch`, the server applies a delta at or above the table's
 * `bulk-batch-threshold` as set-based statements (one `DELETE..JOIN`, not a
 * statement per row), so this is its own document, not an alias of the batch
 * one.
 *
 * @param table - The table's GraphQL name.
 *
 * @example
 * ```ts
 * buildDeltaMutation('orders');
 * // => 'mutation Delta($delta: orders_delta) { orders(delta: $delta) }'
 * ```
 */
export function buildDeltaMutation(table: string): string {
  assertGraphqlName(table, 'table');
  return `mutation Delta($delta: ${table}_delta) { ${table}(delta: $delta) }`;
}

function hasValue(value: unknown): boolean {
  return value !== undefined && value !== null;
}

/**
 * Build the variables for {@link buildDeltaMutation}, checking every row
 * against the table's primary key before anything is sent.
 *
 * - An updated or deleted row must carry every column of `primaryKeys`
 *   (composite keys included). A key value of `0` or `''` counts as present.
 * - A deleted row is reduced to its key columns, so it deletes by key.
 * - A row with no columns is refused: the server would skip it without an
 *   error, which reads as a save that wrote nothing.
 * - A table with no primary key takes only inserted rows.
 *
 * Empty or missing lists are left out.
 *
 * @param delta - The rows to save.
 * @param primaryKeys - The table's primary-key columns, in any order.
 * @returns `{ delta }`, ready to send as the mutation's variables.
 * @throws Error naming the list and index of the first row it refuses.
 */
export function buildDeltaVariables(
  delta: DeltaDocument,
  primaryKeys: readonly string[],
): { delta: DeltaDocument } {
  const requireRow = (list: string, index: number, row: DeltaRow) => {
    if (Object.keys(row).length === 0) {
      throw new Error(`Delta row ${list}[${index}] has no columns.`);
    }
  };
  const requireKey = (list: string, index: number, row: DeltaRow) => {
    if (primaryKeys.length === 0) {
      throw new Error(
        `Delta row ${list}[${index}] needs a primary key, and the table has none: a keyless table takes only inserted rows.`,
      );
    }
    for (const column of primaryKeys) {
      if (!hasValue(row[column])) {
        throw new Error(
          `Delta row ${list}[${index}] is missing primary-key column '${column}'.`,
        );
      }
    }
  };

  const out: DeltaDocument = {};
  if (delta.inserted?.length) {
    out.inserted = delta.inserted.map((row, i) => {
      requireRow('inserted', i, row);
      return { ...row };
    });
  }
  if (delta.updated?.length) {
    out.updated = delta.updated.map((row, i) => {
      requireRow('updated', i, row);
      requireKey('updated', i, row);
      return { ...row };
    });
  }
  if (delta.deleted?.length) {
    out.deleted = delta.deleted.map((row, i) => {
      requireRow('deleted', i, row);
      requireKey('deleted', i, row);
      const key: DeltaRow = {};
      for (const column of primaryKeys) key[column] = row[column];
      return key;
    });
  }
  return { delta: out };
}
