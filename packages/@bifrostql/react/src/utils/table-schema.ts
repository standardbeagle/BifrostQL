import type { QueryClient } from '@tanstack/react-query';
import type {
  DbSchemaProjection,
  DbSchemaTable,
  GrantsProjection,
} from '@bifrostql/types';
import type { BifrostConfig } from '../types';
import { executeWithConfig } from './graphql-client';
import { retryUnlessExpired } from './auth-retry';
import { bifrostCacheScope, bifrostQueryKey } from './invalidation';
import {
  COLUMN_RULE_FIELDS,
  type ColumnRules,
  type TableRules,
} from './validation';

/**
 * Wire shape of the per-table schema query: the policy flags `usePolicy`
 * reads plus every column's validation rules.
 */
export interface TableSchemaQueryData {
  _grants: GrantsProjection;
  _dbSchema?: Array<
    Omit<DbSchemaProjection, 'columns'> & {
      columns: Array<
        DbSchemaProjection['columns'][number] &
          ColumnRules & {
            /** The database or the server fills it: identity, computed, stamped. */
            isReadOnly?: boolean;
          }
      >;
    }
  >;
}

/**
 * The one `_dbSchema` read per table: `usePolicy(table)` and the write hooks'
 * validation share it, so a table's policy and rules are fetched once per
 * identity and cached together.
 */
export const TABLE_SCHEMA_QUERY = `query Policy($table: String!) { _grants _dbSchema(graphQlName: $table) { graphQlName allowedActions primaryKeys columns { readable writable isReadOnly ${COLUMN_RULE_FIELDS} } } }`;

/** The caller's grants alone: `usePolicy()` with no table. */
export const GRANTS_QUERY = 'query Policy { _grants }';

/** Wire shape of {@link GRANTS_QUERY}. */
export interface GrantsQueryData {
  _grants: GrantsProjection;
}

/**
 * The full per-caller model `useDbSchema()` reads: every table with its
 * columns, links, indexes, metadata, validation rules and policy flags, plus
 * `_maxQueryRows`. No user-provided name appears in the text.
 *
 * `_grants` is deliberately not selected: a schema-field server
 * (`SchemaFieldSchemaGenerator`) does not declare it, and selecting it would
 * fail the whole read there. Every column field `TABLE_SCHEMA_QUERY` selects
 * is selected here too, so a `usePolicy(table)` answer can be taken from it.
 */
export const DB_SCHEMA_QUERY = `query DbSchema { _maxQueryRows _dbSchema { schema dbName graphQlName labelColumn primaryKeys isEditable allowedActions metadata { key value } columns { dbName readable writable isPrimaryKey isIdentity isNullable isReadOnly isLargeValue defaultValue enumLabels ${COLUMN_RULE_FIELDS} metadata { key value } } singleJoins { name fieldName sourceColumnNames destinationTable destinationColumnNames } multiJoins { name fieldName sourceColumnNames destinationTable destinationColumnNames } manyToManyJoins { name targetTable junctionTable junctionTargetField sourceColumnNames junctionSourceColumnNames junctionTargetColumnNames targetColumnNames hasPayload } indexes { name isUnique isClustered isPrimaryKey columns } } }`;

/** Wire shape of {@link DB_SCHEMA_QUERY}. */
export interface DbSchemaQueryData {
  /** `Int!` on current servers; absent from an older server's answer. */
  _maxQueryRows?: number | null;
  _dbSchema?: DbSchemaTable[] | null;
}

/** The cache key of the full model for an identity, as `useDbSchema` reads it. */
export function dbSchemaQueryKey(scope: string, identity?: string) {
  return bifrostQueryKey(scope, DB_SCHEMA_QUERY, undefined, identity ?? '');
}

/** The cache key of the grants read for an identity, as `usePolicy()` reads it. */
export function grantsQueryKey(scope: string, identity?: string) {
  return bifrostQueryKey(scope, GRANTS_QUERY, undefined, identity ?? '');
}

/** The cache key of a table's policy-and-rules read, as `usePolicy(table)` reads it. */
export function tableSchemaQueryKey(
  scope: string,
  table: string,
  identity?: string,
) {
  return bifrostQueryKey(scope, TABLE_SCHEMA_QUERY, { table }, identity ?? '');
}

/** One request through the provider's transport, headers and auth hooks. */
export function runSchemaQuery<T>(
  config: BifrostConfig,
  query: string,
  variables?: Record<string, unknown>,
  signal?: AbortSignal,
): Promise<T> {
  return executeWithConfig<T>(config, query, variables, { signal });
}

/** Whether the full model for this identity is in the cache (loaded, loading or failed). */
function hasDbSchemaEntry(
  queryClient: QueryClient,
  config: BifrostConfig,
  identity?: string,
): boolean {
  return (
    queryClient.getQueryCache().find({
      queryKey: dbSchemaQueryKey(bifrostCacheScope(config), identity),
      exact: true,
    }) !== undefined
  );
}

/**
 * A table's policy and rules, in the shape of {@link TABLE_SCHEMA_QUERY}'s
 * answer.
 *
 * When the full model for the identity is in the cache (a `useDbSchema()`
 * on the page, even one that has not answered yet), the table is taken from
 * it and the grants from the grants read, so the page sends one `_dbSchema`
 * request whatever the number of tables. Otherwise the per-table document
 * goes out, as before.
 */
export async function fetchTableSchema(
  queryClient: QueryClient,
  config: BifrostConfig,
  table: string,
  identity?: string,
  signal?: AbortSignal,
): Promise<TableSchemaQueryData> {
  if (!hasDbSchemaEntry(queryClient, config, identity)) {
    return runSchemaQuery<TableSchemaQueryData>(
      config,
      TABLE_SCHEMA_QUERY,
      { table },
      signal,
    );
  }
  const modelKey = dbSchemaQueryKey(bifrostCacheScope(config), identity);
  const grantsKey = grantsQueryKey(bifrostCacheScope(config), identity);
  const [model, grants] = await Promise.all([
    queryClient.fetchQuery<DbSchemaQueryData>({
      queryKey: modelKey,
      retry: retryUnlessExpired(queryClient, modelKey),
      queryFn: ({ signal: own }) =>
        runSchemaQuery<DbSchemaQueryData>(
          config,
          DB_SCHEMA_QUERY,
          undefined,
          own,
        ),
      staleTime: Infinity,
    }),
    queryClient.fetchQuery<GrantsQueryData>({
      queryKey: grantsKey,
      retry: retryUnlessExpired(queryClient, grantsKey),
      queryFn: ({ signal: own }) =>
        runSchemaQuery<GrantsQueryData>(config, GRANTS_QUERY, undefined, own),
      staleTime: Infinity,
    }),
  ]);
  return {
    _grants: grants._grants,
    // `_dbSchema(graphQlName:)` matches the name exactly; so does this.
    _dbSchema: (model._dbSchema ?? []).filter(
      (entry) => entry.graphQlName === table,
    ),
  };
}

/**
 * Before a `usePolicy(table)` refresh: mark the full model and the grants
 * read stale, so an answer taken from them is read again from the server,
 * not from the cache. Nothing is fetched here.
 */
export async function markTableSchemaSourcesStale(
  queryClient: QueryClient,
  config: BifrostConfig,
  identity?: string,
): Promise<void> {
  if (!hasDbSchemaEntry(queryClient, config, identity)) return;
  await Promise.all([
    queryClient.invalidateQueries(
      {
        queryKey: dbSchemaQueryKey(bifrostCacheScope(config), identity),
        exact: true,
      },
      { cancelRefetch: false },
    ),
    queryClient.invalidateQueries(
      {
        queryKey: grantsQueryKey(bifrostCacheScope(config), identity),
        exact: true,
      },
      { cancelRefetch: false },
    ),
  ]);
}

/** The rules out of a table schema answer, or `undefined` when the table is not projected. */
export function rulesFromSchema(
  data: TableSchemaQueryData | undefined,
): TableRules | undefined {
  // The cached entry itself, so its identity is stable across renders.
  return data?._dbSchema?.[0];
}

/**
 * A table's rules for a write that is about to be sent: from the cache when
 * `usePolicy(table)` (or an earlier write) already read them, from the full
 * model when `useDbSchema()` holds it, else one `_dbSchema` request, cached
 * under the same key.
 *
 * Fails open: a table the caller may not see, or a failed read, returns
 * `undefined` and the write goes to the server unchecked. The server enforces
 * the same rules either way.
 */
export async function loadTableRules(
  queryClient: QueryClient,
  config: BifrostConfig,
  table: string,
  identity?: string,
): Promise<TableRules | undefined> {
  try {
    const tableKey = tableSchemaQueryKey(
      bifrostCacheScope(config),
      table,
      identity,
    );
    if (
      queryClient.getQueryData(tableKey) === undefined &&
      hasDbSchemaEntry(queryClient, config, identity)
    ) {
      // Rules only: no grants read for a write that is waiting.
      const model = await queryClient.fetchQuery<DbSchemaQueryData>({
        queryKey: dbSchemaQueryKey(bifrostCacheScope(config), identity),
        queryFn: ({ signal }) =>
          runSchemaQuery<DbSchemaQueryData>(
            config,
            DB_SCHEMA_QUERY,
            undefined,
            signal,
          ),
        staleTime: Infinity,
        // As below: the write waits.
        retry: false,
      });
      return (model._dbSchema ?? []).find(
        (entry) => entry.graphQlName === table,
      );
    }
    const data = await queryClient.ensureQueryData<TableSchemaQueryData>({
      queryKey: tableKey,
      queryFn: ({ signal }) =>
        fetchTableSchema(queryClient, config, table, identity, signal),
      staleTime: Infinity,
      // A write waits on this read; retrying a failed one would only delay it.
      retry: false,
    });
    return rulesFromSchema(data);
  } catch {
    return undefined;
  }
}
