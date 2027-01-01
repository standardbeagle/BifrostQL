import { createContext, useContext, useMemo } from 'react';
import type { ComponentType } from 'react';
import { useBifrost } from '@bifrostql/react';
import { resolveEntityQueryName } from '@bifrostql/app-shell';
import type { SchemaTableIdentity } from '@bifrostql/app-shell';

/** Resolve an app-metadata entity key to the GraphQL root field the server serves. */
export type QueryNameResolver = (entityKey: string) => string;

const QueryNamesContext = createContext<QueryNameResolver | null>(null);

const SCHEMA_TABLES_QUERY =
  'query EntityTables { _dbSchema { schema dbName graphQlName } }';

/** The resolver of the surrounding {@link withQueryNames} screen. */
export function useQueryNames(): QueryNameResolver {
  const resolve = useContext(QueryNamesContext);
  if (!resolve) {
    throw new Error('useQueryNames must be used within withQueryNames');
  }
  return resolve;
}

/**
 * Render a screen once `_dbSchema` has said what the server calls each table,
 * so the screen never queries a name it made up. A table the server does not
 * list keeps its table name, and the server's refusal shows on the screen.
 */
export function withQueryNames<P extends object>(Screen: ComponentType<P>) {
  return function WithQueryNames(props: P) {
    const { data, error } = useBifrost<{ _dbSchema: SchemaTableIdentity[] }>(
      SCHEMA_TABLES_QUERY,
    );
    const tables = data?._dbSchema;
    const resolve = useMemo<QueryNameResolver | null>(
      () =>
        tables
          ? (entityKey) =>
              resolveEntityQueryName(entityKey, tables) ??
              entityKey.slice(entityKey.indexOf('.') + 1)
          : null,
      [tables],
    );

    if (resolve) {
      return (
        <QueryNamesContext.Provider value={resolve}>
          <Screen {...props} />
        </QueryNamesContext.Provider>
      );
    }
    return error ? (
      <p role="alert">Failed to read the database schema: {error.message}</p>
    ) : (
      <p>Loading…</p>
    );
  };
}
