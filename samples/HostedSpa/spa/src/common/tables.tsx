import { createContext, useContext, useMemo } from 'react';
import type { ComponentType } from 'react';
import { useDbSchema } from '@bifrostql/react';
import {
  resolveEntityQueryName,
  usePolicy,
  useSession,
} from '@bifrostql/app-shell';
import { toColumnValue } from './rows';
import type { ServedTable } from './rows';

interface Served {
  table: (entityKey: string) => ServedTable;
  isAdmin: boolean;
}

const ServedContext = createContext<Served | null>(null);

function useServed(): Served {
  const served = useContext(ServedContext);
  if (!served) {
    throw new Error('useTable must be used within withTables');
  }
  return served;
}

/** The server's description of an app-metadata entity's table. */
export function useTable(entityKey: string): ServedTable {
  const { table } = useServed();
  return useMemo(() => table(entityKey), [table, entityKey]);
}

/**
 * Whether the server grants the caller the sample's admin role. It decides
 * which overlay fields marked `visible: false` are shown.
 */
export function useIsAdmin(): boolean {
  return useServed().isAdmin;
}

/**
 * Render a screen once `_dbSchema` has answered for the signed-in caller, so
 * the screen takes table names, keys and permitted actions from the server. A
 * table the server does not list keeps its table name and allows nothing.
 */
export function withTables<P extends object>(Screen: ComponentType<P>) {
  return function WithTables(props: P) {
    const { identity } = useSession();
    const schema = useDbSchema({ identity: identity?.id });
    const policy = usePolicy();
    const { tables } = schema;
    const isAdmin = policy.grants.includes('admin');

    const served = useMemo<Served>(
      () => ({
        isAdmin,
        table: (entityKey) => {
          const name =
            resolveEntityQueryName(entityKey, tables) ??
            entityKey.slice(entityKey.indexOf('.') + 1);
          const found = tables.find((item) => item.graphQlName === name);
          const column = (columnName: string) =>
            found?.columns.find((item) => item.graphQlName === columnName);
          return {
            name,
            keys: found?.primaryKeys ?? [],
            can: (action) => found?.allowedActions.includes(action) ?? false,
            readable: (columnName) => column(columnName)?.readable ?? false,
            writable: (columnName) => {
              const answer = column(columnName);
              return (answer?.writable ?? false) && !answer?.isReadOnly;
            },
            value: (columnName, raw) =>
              toColumnValue(column(columnName)?.paramType, raw),
          };
        },
      }),
      [tables, isAdmin],
    );

    if (schema.isError) {
      return (
        <p role="alert">
          Failed to read the database schema: {schema.error?.message}
        </p>
      );
    }
    if (schema.isLoading || policy.isLoading) {
      return <p>Loading…</p>;
    }
    return (
      <ServedContext.Provider value={served}>
        <Screen {...props} />
      </ServedContext.Provider>
    );
  };
}
