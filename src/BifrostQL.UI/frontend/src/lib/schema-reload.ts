/**
 * Reads the connected database's schema again without reconnecting (the `schema-reload` bridge
 * kind, `MetadataBridgeHandlers.cs`). The host reads a schema once per connect, so a table made or
 * altered in the SQL pane is invisible to every other pane until this runs.
 *
 * A successful reload is announced on `window` as {@link SCHEMA_RELOADED_EVENT}: a pane or shell
 * that caches the schema (the Data editor caches it per mount) listens with
 * {@link useSchemaReloaded} and reads it again.
 */
import { useEffect, useRef } from 'react';
import { isAnyBridgeAvailable, sendBridgeRequest } from './native-bridge';

/** The `window` event a successful reload dispatches; its detail is {@link SchemaReloaded}. */
export const SCHEMA_RELOADED_EVENT = 'bifrost:schema-reloaded';

export interface SchemaReloaded {
  /** How many tables the reloaded schema has. */
  tables: number;
}

/** Whether this window can ask for a reload: the desktop bridge (or its HTTP test mirror) is up. */
export function canReloadSchema(): boolean {
  return isAnyBridgeAvailable();
}

/**
 * Asks the host to read the schema again and waits until it is loaded. Rejects with the host's
 * message when the new schema does not load (a rule that names a dropped column).
 */
export async function reloadSchema(): Promise<SchemaReloaded> {
  const raw = await sendBridgeRequest<unknown>('schema-reload', {}, { timeoutMs: 120_000 });
  const tables = typeof raw === 'object' && raw !== null && typeof (raw as { tables?: unknown }).tables === 'number'
    ? (raw as { tables: number }).tables
    : null;
  if (tables === null) throw new Error('The schema-reload answer was not in the expected shape.');
  const detail: SchemaReloaded = { tables };
  window.dispatchEvent(new CustomEvent<SchemaReloaded>(SCHEMA_RELOADED_EVENT, { detail }));
  return detail;
}

/** Calls `onReloaded` after every successful {@link reloadSchema}, from any pane. */
export function useSchemaReloaded(onReloaded: (detail: SchemaReloaded) => void): void {
  const latest = useRef(onReloaded);
  useEffect(() => { latest.current = onReloaded; }, [onReloaded]);
  useEffect(() => {
    const listener = (event: Event) => latest.current((event as CustomEvent<SchemaReloaded>).detail);
    window.addEventListener(SCHEMA_RELOADED_EVENT, listener);
    return () => window.removeEventListener(SCHEMA_RELOADED_EVENT, listener);
  }, []);
}

/** A DDL statement (CREATE, ALTER, DROP, RENAME): after one runs, the schema the panes hold is stale. */
export function isSchemaChangingStatement(sql: string): boolean {
  // Leading comments and whitespace do not count.
  const text = sql.replace(/^(?:\s+|--[^\n]*(?:\n|$)|\/\*[\s\S]*?\*\/)*/, '');
  return /^(?:create|alter|drop|rename)\b/i.test(text);
}
