import type { QueryClient } from '@tanstack/react-query';
import type { DbSchemaProjection, GrantsProjection } from '@bifrostql/types';
import type { BifrostConfig } from '../types';
import { executeGraphQL } from './graphql-client';
import { bifrostQueryKey } from './invalidation';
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
    DbSchemaProjection & {
      columns: Array<DbSchemaProjection['columns'][number] & ColumnRules>;
    }
  >;
}

/**
 * The one `_dbSchema` read per table: `usePolicy(table)` and the write hooks'
 * validation share it, so a table's policy and rules are fetched once per
 * identity and cached together.
 */
export const TABLE_SCHEMA_QUERY = `query Policy($table: String!) { _grants _dbSchema(graphQlName: $table) { graphQlName allowedActions columns { readable writable ${COLUMN_RULE_FIELDS} } } }`;

/** The rules out of a table schema answer, or `undefined` when the table is not projected. */
export function rulesFromSchema(
  data: TableSchemaQueryData | undefined,
): TableRules | undefined {
  // The cached entry itself, so its identity is stable across renders.
  return data?._dbSchema?.[0];
}

/**
 * A table's rules for a write that is about to be sent: from the cache when
 * `usePolicy(table)` (or an earlier write) already read them, else one
 * `_dbSchema` request, cached under the same key.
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
  const variables = { table };
  try {
    const data = await queryClient.ensureQueryData<TableSchemaQueryData>({
      queryKey: bifrostQueryKey(
        config.endpoint,
        TABLE_SCHEMA_QUERY,
        variables,
        identity ?? '',
      ),
      queryFn: ({ signal }) =>
        executeGraphQL<TableSchemaQueryData>(
          config.endpoint,
          config.headers ?? {},
          TABLE_SCHEMA_QUERY,
          variables,
          signal,
          config.getToken,
          {
            refreshToken: config.refreshToken,
            onSessionExpired: config.onSessionExpired,
          },
        ),
      staleTime: Infinity,
      // A write waits on this read; retrying a failed one would only delay it.
      retry: false,
    });
    return rulesFromSchema(data);
  } catch {
    return undefined;
  }
}
