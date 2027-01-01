import { describe, expect, it, vi } from 'vitest';
import { errorBufferLocation, runSqlStatements } from './sql-runner';
import type { SqlResult, SqlScriptResult } from './sql-bridge';
import type { SqlStatement } from './sql-statements';

const stmt = (text: string, from = 0): SqlStatement => ({ text, from, to: from + text.length });

const emptyResult: SqlResult = { columns: [], rows: [], rowsAffected: 1, truncated: false };

describe('runSqlStatements', () => {
  it('sends every statement in one call and returns one outcome each, in order', async () => {
    const exec = vi.fn(async (statements: string[]): Promise<SqlScriptResult> => ({
      outcomes: statements.map((sql) => ({ result: { ...emptyResult, columns: [{ name: sql, type: 'text' }] }, elapsedMs: 3 })),
      transaction: 'none',
    }));
    const { outcomes, skipped, transaction } = await runSqlStatements([stmt('SELECT 1'), stmt('SELECT 2')], exec);
    expect(exec.mock.calls).toEqual([[['SELECT 1', 'SELECT 2']]]);
    expect(outcomes.map((o) => o.result?.columns[0].name)).toEqual(['SELECT 1', 'SELECT 2']);
    expect(outcomes.map((o) => o.elapsedMs)).toEqual([3, 3]);
    expect(skipped).toEqual([]);
    expect(transaction).toBe('none');
  });

  it('pins the failure to its statement and reports the ones after it as skipped', async () => {
    // The host stopped at the second of three statements.
    const exec = async (): Promise<SqlScriptResult> => ({
      outcomes: [{ result: emptyResult, elapsedMs: 1 }, { error: { message: 'syntax error near BOOM' }, elapsedMs: 1 }],
      transaction: 'rolledBack',
    });
    const tail = stmt('UPDATE c SET y = 2', 15);
    const { outcomes, skipped, transaction } = await runSqlStatements([stmt('SELECT 1'), stmt('BOOM', 9), tail], exec);
    expect(outcomes).toHaveLength(2);
    expect(outcomes[1].error).toMatch(/BOOM/);
    expect(outcomes[1].statement.from).toBe(9);
    expect(skipped).toEqual([tail]);
    expect(transaction).toBe('rolledBack');
  });
});

// UI-027: every error read "error at offset 0" (the statement's start), though
// PostgreSQL reports POSITION and SQL Server a line. The location the host sends
// rides on the outcome and becomes a line and column in the editor buffer.
describe('error location', () => {
  it('keeps the host location and summary on the failed outcome', async () => {
    const exec = async (): Promise<SqlScriptResult> => ({
      outcomes: [{ error: { message: 'relation "nope" does not exist', position: 15, summary: 'No such table.' }, elapsedMs: 1 }],
      transaction: 'none',
    });
    const { outcomes } = await runSqlStatements([stmt('SELECT * FROM nope')], exec);
    expect(outcomes[0].errorLocation).toEqual({ position: 15 });
    expect(outcomes[0].errorSummary).toBe('No such table.');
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
