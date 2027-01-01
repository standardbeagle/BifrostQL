/**
 * Raw SQL execution over the Photino native bridge.
 *
 * This is a Photino-only channel: it runs SQL against the desktop host's
 * currently-active database connection entirely in-process via the
 * `exec-sql-script` bridge handler (`RawSqlBridgeHandler.cs`). Nothing here touches the localhost
 * HTTP/GraphQL surface, so it works even when the GraphQL endpoint has no
 * connection bound, and credentials never cross a socket.
 *
 * Results come back columnar (columns + positional row arrays) so the grid can
 * preserve column order and tolerate duplicate / empty column names — neither
 * of which survives a name-keyed object shape.
 */

import {
  isAnyBridgeAvailable,
  probeBridgeAvailability,
  sendBridgeRequest,
} from "./native-bridge";

export interface SqlColumn {
  name: string;
  /** Provider data-type name (e.g. "int", "TEXT", "varchar"). May be empty. */
  type: string;
}

/**
 * A row is a positional array aligned to `columns`. Cell values are whatever
 * System.Text.Json produced from the DB value: string, number, boolean, null,
 * or (for dates/blobs/etc.) a string/base64 representation.
 */
export type SqlRow = unknown[];

export interface SqlResult {
  columns: SqlColumn[];
  rows: SqlRow[];
  /** Affected-row count for non-SELECT statements; provider-defined for SELECT. */
  rowsAffected: number;
  /** True when the result was capped at `maxRows` and more rows exist. */
  truncated: boolean;
}

/** One statement that ran: its result, or the host's error payload. */
export type SqlScriptOutcome = { elapsedMs: number } & (
  | { result: SqlResult; error?: undefined }
  | { error: unknown; result?: undefined }
);

/**
 * What became of a transaction the script did not commit: `none` was left open,
 * it was `rolledBack`, or the connection was gone before the host could ask
 * (`unknown`; the database undoes what was not committed).
 */
export type UncommittedTransaction = "none" | "rolledBack" | "unknown";

export interface SqlScriptResult {
  /** One per statement that ran. The host stops at the first error, so only the last can be one. */
  outcomes: SqlScriptOutcome[];
  transaction: UncommittedTransaction;
}

export interface ExecSqlScriptOptions {
  /** Cap on rows returned per result set. Defaults to the host's value (1000). */
  maxRows?: number;
  /** Command timeout per statement in seconds. Defaults to the host's value (30). */
  timeout?: number;
}

// A long query can outlast the 10s generic bridge default. Pad the bridge-side
// deadline well past the host command timeout so a slow-but-valid query reports
// a real DB timeout rather than a premature bridge timeout. Per statement: the
// script is one request.
const BRIDGE_TIMEOUT_MS_PER_STATEMENT = 60_000;
// setTimeout fires at once for a longer delay.
const MAX_TIMER_MS = 2 ** 31 - 1;

/**
 * Whether the raw-SQL channel is usable — inside Photino, or against a host
 * started with `--enable-http-bridge`. Synchronous, so it reports the HTTP
 * transport only after {@link probeSqlBridge} has resolved.
 */
export function isSqlBridgeAvailable(): boolean {
  return isAnyBridgeAvailable();
}

/**
 * Resolves once it is known whether a bridge is reachable. The native probe is
 * synchronous but the HTTP one cannot be, so anything gating UI on the bridge
 * must await this before trusting {@link isSqlBridgeAvailable}.
 */
export function probeSqlBridge(): Promise<boolean> {
  return probeBridgeAvailability();
}

/**
 * Runs statements in order on the host's active connection, as one database
 * session, and stops at the first error. A statement the database refuses is an
 * outcome; this rejects with a `BridgeError` only when there is no answer at all
 * (no bridge, no connection chosen, the request timed out).
 */
export function execSqlScript(statements: string[], options?: ExecSqlScriptOptions): Promise<SqlScriptResult> {
  return sendBridgeRequest<SqlScriptResult>(
    "exec-sql-script",
    { statements, maxRows: options?.maxRows, timeout: options?.timeout },
    { timeoutMs: Math.min(statements.length * BRIDGE_TIMEOUT_MS_PER_STATEMENT, MAX_TIMER_MS) },
  );
}
