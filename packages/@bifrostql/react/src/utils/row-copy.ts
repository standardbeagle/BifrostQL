/**
 * Clipboard text for grid cells and rows: a cell's value, rows as TSV (what a
 * spreadsheet pastes), a row as JSON, and a row as an SQL INSERT quoted for the
 * connected engine.
 *
 * The SQL quoting mirrors the server's `ISqlDialect` conventions
 * (`SqlServerDialect`, `PostgresDialect`, `MySqlDialect`, `SqliteDialect`):
 * identifiers in `[x]`, `"x"` or `` `x` `` with the closing quote doubled,
 * string literals in single quotes with `'` doubled. The text is for a person
 * to paste into a SQL tool; nothing here is sent to the server.
 */

import { neutralizeFormula } from './table-export';

/** The database engines whose SQL quoting {@link rowToInsert} knows. */
export type SqlDialectName = 'sqlserver' | 'postgres' | 'mysql' | 'sqlite';

/** How a column's value is written as an SQL literal. */
export type SqlValueKind = 'number' | 'boolean' | 'text';

/** One column of a copied row. */
export interface CopyColumn {
  /** The column's field name: the row key it is read from, and its JSON key. */
  name: string;
  /** The database column name the INSERT writes; defaults to `name`. */
  dbName?: string;
  /** Header text for TSV; defaults to `name`. */
  label?: string;
  /** How the INSERT writes the value; `text` (quoted) when omitted. */
  kind?: SqlValueKind;
}

/**
 * A value as clipboard text: empty for NULL, JSON for an object or array,
 * the value's own text otherwise.
 */
export function cellCopyText(value: unknown): string {
  if (value === null || value === undefined) return '';
  if (typeof value === 'string') return value;
  if (typeof value === 'object') return JSON.stringify(value);
  return String(value);
}

function tsvField(raw: string): string {
  // Pasted into a spreadsheet, `=cmd|...` runs as a formula: neutralised as
  // every CSV and TSV export is (OWASP CSV injection).
  const text = neutralizeFormula(raw);
  // A tab, newline or quote inside a field would split the paste; quote the
  // field and double its quotes, as spreadsheets read it.
  return /[\t\n\r"]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text;
}

/**
 * Rows as tab-separated text, a header line of column labels first. A field
 * holding a tab, line break or quote is quoted, and one a spreadsheet would
 * run as a formula gets a leading `'` (see `neutralizeFormula`).
 */
export function rowsToTsv(
  columns: readonly CopyColumn[],
  rows: readonly Record<string, unknown>[],
): string {
  const lines = [columns.map((c) => tsvField(c.label ?? c.name)).join('\t')];
  for (const row of rows) {
    lines.push(
      columns.map((c) => tsvField(cellCopyText(row[c.name]))).join('\t'),
    );
  }
  return lines.join('\n');
}

/** A row as an indented JSON object of the given columns (a missing value is `null`). */
export function rowToJson(
  columns: readonly CopyColumn[],
  row: Record<string, unknown>,
): string {
  return JSON.stringify(
    Object.fromEntries(columns.map((c) => [c.name, row[c.name] ?? null])),
    null,
    2,
  );
}

/** An identifier quoted for `dialect`; standard SQL double quotes when it is unknown. */
export function quoteSqlIdentifier(
  name: string,
  dialect?: SqlDialectName,
): string {
  switch (dialect) {
    case 'sqlserver':
      return `[${name.replace(/]/g, ']]')}]`;
    case 'mysql':
      return `\`${name.replace(/`/g, '``')}\``;
    default:
      return `"${name.replace(/"/g, '""')}"`;
  }
}

// Each digit run has one way to match: `\d+\.?\d*` let a run of digits split
// between `\d+` and `\d*` in n ways, so a long digit run that fails at the
// end (`000…0x`) backtracked quadratically.
const NUMERIC_LITERAL = /^-?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?$/;

function quoteString(text: string, dialect?: SqlDialectName): string {
  // MySQL reads a backslash in a string as an escape unless the server runs
  // NO_BACKSLASH_ESCAPES; doubling it keeps the stored text exact by default.
  const body = (
    dialect === 'mysql' ? text.replace(/\\/g, '\\\\') : text
  ).replace(/'/g, "''");
  return dialect === 'sqlserver' ? `N'${body}'` : `'${body}'`;
}

/**
 * A value as an SQL literal for `dialect`: `NULL`, a bare number for a number
 * column whose value is a number literal (a BigInt or decimal key carried as
 * a string stays exact), the engine's boolean, or a quoted string. Anything
 * else, a number column holding text included, is quoted rather than trusted.
 */
export function sqlLiteral(
  value: unknown,
  kind: SqlValueKind,
  dialect?: SqlDialectName,
): string {
  if (value === null || value === undefined) return 'NULL';
  if (kind === 'boolean' && typeof value === 'boolean') {
    if (dialect === 'postgres' || dialect === undefined)
      return value ? 'TRUE' : 'FALSE';
    return value ? '1' : '0';
  }
  if (
    kind === 'number' &&
    (typeof value === 'number' ||
      typeof value === 'bigint' ||
      typeof value === 'string')
  ) {
    const text = String(value);
    if (NUMERIC_LITERAL.test(text)) return text;
  }
  return quoteString(cellCopyText(value), dialect);
}

/** What {@link rowToInsert} writes. */
export interface InsertTarget {
  /** The table's database name. */
  table: string;
  /** Its schema, written as a qualifier where the engine has one (not SQLite). */
  schema?: string;
  columns: readonly CopyColumn[];
  row: Record<string, unknown>;
  /** The connected engine; standard SQL quoting when unknown. */
  dialect?: SqlDialectName;
}

/** One `INSERT INTO … (…) VALUES (…);` statement for a row, quoted for its engine. */
export function rowToInsert({
  table,
  schema,
  columns,
  row,
  dialect,
}: InsertTarget): string {
  const name =
    schema && dialect !== 'sqlite'
      ? `${quoteSqlIdentifier(schema, dialect)}.${quoteSqlIdentifier(table, dialect)}`
      : quoteSqlIdentifier(table, dialect);
  const names = columns
    .map((c) => quoteSqlIdentifier(c.dbName ?? c.name, dialect))
    .join(', ');
  const values = columns
    .map((c) => sqlLiteral(row[c.name], c.kind ?? 'text', dialect))
    .join(', ');
  return `INSERT INTO ${name} (${names}) VALUES (${values});`;
}
