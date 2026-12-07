import { describe, expect, it, vi } from 'vitest';
import { errorBufferLocation, runSqlStatements } from './sql-runner';
import { BridgeError } from './native-bridge';
import type { SqlResult } from './sql-bridge';
import type { SqlStatement } from './sql-statements';

const stmt = (text: string, from = 0): SqlStatement => ({ text, from, to: from + text.length });

const emptyResult: SqlResult = { columns: [], rows: [], rowsAffected: 1, truncated: false };

describe('runSqlStatements', () => {
  it('runs statements in order and returns one outcome each', async () => {
    // Arrange
    const exec = vi.fn(async (sql: string): Promise<SqlResult> => ({
      ...emptyResult,
      columns: [{ name: sql, type: 'text' }],
    }));
    // Act
    const { outcomes, skipped } = await runSqlStatements(
      [stmt('SELECT 1'), stmt('SELECT 2')],
      exec,
    );
    // Assert — order preserved, each statement executed once.
    expect(exec.mock.calls.map((c) => c[0])).toEqual(['SELECT 1', 'SELECT 2']);
    expect(outcomes.map((o) => o.result?.columns[0].name)).toEqual(['SELECT 1', 'SELECT 2']);
    expect(skipped).toEqual([]);
  });

  it('stops at the first failing statement and never runs the rest', async () => {
    // Arrange — the middle statement throws; the third must not reach the database.
    const exec = vi.fn(async (sql: string): Promise<SqlResult> => {
      if (sql === 'BOOM') throw new Error('syntax error near BOOM');
      return emptyResult;
    });
    const tail = stmt('UPDATE c SET y = 2', 15);
    // Act
    const { outcomes, skipped } = await runSqlStatements(
      [stmt('SELECT 1'), stmt('BOOM', 9), tail],
      exec,
    );
    // Assert — the failure is pinned to its statement/offset and the tail is skipped.
    expect(exec.mock.calls.map((c) => c[0])).toEqual(['SELECT 1', 'BOOM']);
    expect(outcomes).toHaveLength(2);
    expect(outcomes[1].error).toMatch(/BOOM/);
    expect(outcomes[1].statement.from).toBe(9);
    expect(skipped).toEqual([tail]);
  });
});

// UI-027: every error read "error at offset 0" (the statement's start), though
// PostgreSQL reports POSITION and SQL Server a line. The location the host sends
// rides on the outcome and becomes a line and column in the editor buffer.
describe('error location', () => {
  it('keeps the BridgeError location on the failed outcome', async () => {
    const exec = vi.fn(async (): Promise<SqlResult> => {
      throw new BridgeError('error', 'relation "nope" does not exist', { position: 15 });
    });
    const { outcomes } = await runSqlStatements([stmt('SELECT * FROM nope')], exec);
    expect(outcomes[0].errorLocation).toEqual({ position: 15 });
  });

  it('maps a PostgreSQL position to the line and column in the buffer', () => {
    // The second statement starts on line 3; "nope" is its 15th character.
    const source = 'SELECT 1;\n\nSELECT * FROM nope;';
    const second = stmt('SELECT * FROM nope', source.indexOf('SELECT *'));
    expect(errorBufferLocation(source, second, { position: 15 })).toEqual({ line: 3, column: 15 });
  });

  it('maps a SQL Server line onto the statement start line', () => {
    const source = 'SELECT 1;\nSELECT 2 AS a,\n  FROM';
    const second = stmt('SELECT 2 AS a,\n  FROM', source.indexOf('SELECT 2'));
    expect(errorBufferLocation(source, second, { line: 2 })).toEqual({ line: 3 });
  });

  it('falls back to the line the statement starts on', () => {
    const source = '\n\n  SELEC 1';
    expect(errorBufferLocation(source, stmt('SELEC 1', 4))).toEqual({ line: 3 });
  });
});
