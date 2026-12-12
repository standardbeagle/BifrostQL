/**
 * Reads the connected database's schema again without reconnecting (the `schema-reload` bridge
 * kind, `MetadataBridgeHandlers.cs`). The host reads a schema once per connect, so a table made or
 * altered in the SQL pane is invisible to every other pane until this runs.
 *
 * A successful reload is announced on `window` as {@link SCHEMA_RELOADED_EVENT}: a pane or shell
 * that caches the schema listens and reads it again. One mechanism: the Data editor remounts
 * ({@link useSchemaReloaded} in App.tsx); every other pane re-reads in place, keyed on
 * {@link useSchemaGeneration} (directly, or through the shell's {@link useSchemaScopedFetcher}).
 */
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { GraphQLFetcher } from '@standardbeagle/edit-db';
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

/**
 * A number that changes after every successful {@link reloadSchema}, from any pane. A schema
 * read keyed on it (an effect dependency) reads again after a reload, without a remount, so a
 * pane's unsaved draft survives: the builder-bridge readers (Query builder, Form builder, the
 * Performance pane's pickers) list it in their schema effect, and the shell derives the panes'
 * GraphQL fetcher from it ({@link useSchemaScopedFetcher}).
 */
export function useSchemaGeneration(): number {
  const [generation, setGeneration] = useState(0);
  useSchemaReloaded(useCallback(() => setGeneration((value) => value + 1), []));
  return generation;
}

/**
 * The panes' GraphQL fetcher, a new object after every schema reload. Every secondary pane
 * (Charts, Pivot, ER diagram, Reports, Dashboards, Assistant, Form builder's runner) reads
 * `_dbSchema` in an effect keyed on its fetcher, so a new fetcher is a re-read of the schema in
 * every mounted pane at once, with their drafts kept. Requests still go through `fetcher`.
 * Null while `fetcher` is.
 */
export function useSchemaScopedFetcher<T extends GraphQLFetcher>(fetcher: T | null): GraphQLFetcher | null {
  const generation = useSchemaGeneration();
  // `generation` is the point: a new identity per reload.
  return useMemo(() => (fetcher ? { query: fetcher.query.bind(fetcher) } as GraphQLFetcher : null), [fetcher, generation]);
}

/** A DDL statement (CREATE, ALTER, DROP, RENAME): after one runs, the schema the panes hold is stale. */
export function isSchemaChangingStatement(sql: string): boolean {
  // Leading comments and whitespace do not count.
  const text = sql.replace(/^(?:\s+|--[^\n]*(?:\n|$)|\/\*[\s\S]*?\*\/)*/, '');
  return /^(?:create|alter|drop|rename)\b/i.test(text);
}
