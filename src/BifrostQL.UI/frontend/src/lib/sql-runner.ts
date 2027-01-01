/**
 * Runs a parsed batch of SQL statements and pairs each one with its outcome (result
 * set, or error text pinned to the statement's source offset). Kept separate from the
 * React console so it is unit-testable without a DOM or the Photino bridge.
 *
 * The whole batch goes to the host in one call, which runs it in order on one database
 * session (so a transaction spans its statements) and stops at the first failing one.
 * Later statements are reported as skipped, never run: they were written assuming the
 * earlier ones succeeded, and a mis-split block body (or a failed CREATE) must not
 * leave its tail running on its own.
 */

import { bridgeErrorFromPayload, type BridgeErrorLocation } from './native-bridge';
import type { SqlResult, SqlScriptResult, UncommittedTransaction } from './sql-bridge';
import type { SqlStatement } from './sql-statements';

export interface StatementOutcome {
  statement: SqlStatement;
  /** Present when the statement succeeded. */
  result?: SqlResult;
  /** Present when the statement failed; the message to surface at its offset. */
  error?: string;
  /** Where in the statement the database put the error, when it said. */
  errorLocation?: BridgeErrorLocation;
  /** A plain sentence for the kind of error, shown before the database's text (R2-08). */
  errorSummary?: string;
  elapsedMs: number;
}

/** A 1-based line and, when known, column in the editor buffer. */
export interface BufferLocation {
  line: number;
  column?: number;
}

/**
 * Where a failed statement's error sits in the editor buffer `source`. A
 * `position` (PostgreSQL: 1-based character index into the statement text,
 * which starts at `statement.from`) gives line and column; a `line` (SQL Server:
 * 1-based line of the statement) gives the buffer line; neither gives the line
 * the statement starts on.
 */
export function errorBufferLocation(
  source: string,
  statement: SqlStatement,
  location?: BridgeErrorLocation,
): BufferLocation {
  const lineAndColumn = (offset: number): { line: number; column: number } => {
    const before = source.slice(0, Math.max(0, Math.min(offset, source.length)));
    const lastBreak = before.lastIndexOf('\n');
    return { line: before.split('\n').length, column: offset - lastBreak };
  };
  if (location?.position !== undefined) {
    return lineAndColumn(statement.from + location.position - 1);
  }
  const start = lineAndColumn(statement.from).line;
  if (location?.line !== undefined) return { line: start + location.line - 1 };
  return { line: start };
}

export interface SqlBatchResult {
  /** One outcome per statement that ran; the last one carries the error when the batch stopped. */
  outcomes: StatementOutcome[];
  /** Statements not run because an earlier statement failed. */
  skipped: SqlStatement[];
  /** What became of a transaction the batch did not commit. */
  transaction: UncommittedTransaction;
}

export async function runSqlStatements(
  statements: SqlStatement[],
  exec: (statements: string[]) => Promise<SqlScriptResult>,
): Promise<SqlBatchResult> {
  const script = await exec(statements.map((statement) => statement.text));
  const outcomes = script.outcomes.map(({ result, error, elapsedMs }, i): StatementOutcome => {
    const statement = statements[i];
    if (result) return { statement, result, elapsedMs };
    const { message, location, summary } = bridgeErrorFromPayload(error);
    return { statement, error: message, errorLocation: location, errorSummary: summary, elapsedMs };
  });
  return { outcomes, skipped: statements.slice(outcomes.length), transaction: script.transaction };
}
