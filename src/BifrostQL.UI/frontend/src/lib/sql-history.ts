/**
 * Recent-history ring for executed SQL statements.
 *
 * SqlConsole records every executed statement via {@link recordSqlStatement} and offers
 * them back in its History picker ({@link loadSqlHistory}, {@link historyLabel}). History persists to localStorage so it survives a window reopen but stays on
 * the desktop machine, never crossing a wire — consistent with the console being a
 * desktop-bridge-only, local-user feature.
 *
 * Entries are newest-first, capped at {@link SQL_HISTORY_CAPACITY}, and a re-run of the
 * statement already at the head is de-duplicated rather than piling up repeats.
 */

export interface SqlHistoryEntry {
  sql: string;
  /** Epoch milliseconds when the statement was executed. */
  executedAt: number;
}

export const SQL_HISTORY_KEY = 'bifrostql_sql_history';
export const SQL_HISTORY_CAPACITY = 50;

function defaultStorage(): Storage | null {
  return typeof localStorage === 'undefined' ? null : localStorage;
}

/** Reads the persisted history, newest-first. Returns [] on absent/corrupt data. */
export function loadSqlHistory(storage: Storage | null = defaultStorage()): SqlHistoryEntry[] {
  if (!storage) return [];
  try {
    const raw = storage.getItem(SQL_HISTORY_KEY);
    if (!raw) return [];
    const parsed: unknown = JSON.parse(raw);
    if (!Array.isArray(parsed)) return [];
    return parsed.filter(
      (e): e is SqlHistoryEntry =>
        typeof e === 'object' &&
        e !== null &&
        typeof (e as SqlHistoryEntry).sql === 'string' &&
        typeof (e as SqlHistoryEntry).executedAt === 'number',
    );
  } catch {
    return [];
  }
}

/**
 * Records an executed statement at the head of the ring and returns the updated list.
 * Blank statements are ignored; a statement identical to the current head is not
 * duplicated (its timestamp is refreshed instead).
 */
export function recordSqlStatement(
  sql: string,
  storage: Storage | null = defaultStorage(),
  now: () => number = Date.now,
): SqlHistoryEntry[] {
  const trimmed = sql.trim();
  const existing = loadSqlHistory(storage);
  if (trimmed.length === 0) return existing;

  const withoutHeadDupe =
    existing.length > 0 && existing[0].sql === trimmed ? existing.slice(1) : existing;
  const next = [{ sql: trimmed, executedAt: now() }, ...withoutHeadDupe].slice(
    0,
    SQL_HISTORY_CAPACITY,
  );

  if (storage) {
    try {
      storage.setItem(SQL_HISTORY_KEY, JSON.stringify(next));
    } catch {
      // A full/blocked storage quota must not fail an otherwise-successful query run.
    }
  }
  return next;
}

/** The longest option text {@link historyLabel} returns. */
export const SQL_HISTORY_LABEL_LENGTH = 80;

/**
 * A history entry's text in the History picker: the statement on one line, and
 * when it is too long, its start and its end around an ellipsis. Cutting only the
 * end made statements that differ at the end (a column alias, a WHERE value) read
 * the same (A-21). The option's title still holds the whole statement.
 */
export function historyLabel(sql: string, max: number = SQL_HISTORY_LABEL_LENGTH): string {
  const text = sql.replace(/\s+/g, ' ').trim();
  if (text.length <= max) return text;
  // The end carries the part that tells similar statements apart; the start says what kind it is.
  const tail = Math.floor((max - 1) / 2);
  const head = max - 1 - tail;
  return `${text.slice(0, head).trimEnd()}…${text.slice(text.length - tail).trimStart()}`;
}
