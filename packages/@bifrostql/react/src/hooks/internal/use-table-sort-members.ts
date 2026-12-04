import { useMemo } from 'react';
import { useBifrost } from '../use-bifrost';
import { isGraphqlName } from '../../utils/graphql-identifiers';

/**
 * The table's sort-enum members, read once per table by introspection:
 * `__type(name: "<Table>SortEnum") { enumValues { name } }`. The type name
 * travels as a variable and is built only from a valid GraphQL name.
 */
export const SORT_MEMBERS_QUERY =
  'query SortMembers($name: String!) { __type(name: $name) { enumValues { name } } }';

interface SortMembersAnswer {
  __type?: { enumValues?: Array<{ name: string }> | null } | null;
}

/**
 * Which `<link>__<column>` sort members the server offers for `table`, so a
 * dotted column (`clients.name`) is offered as a sort only when the server
 * can sort by it: a one-level path whose first segment is a to-one link and
 * whose column the server publishes. Reads nothing unless `enabled` (the table
 * has a sortable dotted column). `null` while the answer is pending, on an
 * error, or when introspection is off: no dotted column is sortable then.
 */
export function useTableSortMembers(
  table: string,
  enabled: boolean,
): ReadonlySet<string> | null {
  const active = enabled && isGraphqlName(table);
  const result = useBifrost<SortMembersAnswer>(
    SORT_MEMBERS_QUERY,
    { name: `${table}SortEnum` },
    { enabled: active, retry: false, staleTime: Infinity },
  );
  const values = active ? result.data?.__type?.enumValues : undefined;
  return useMemo(
    () => (values ? new Set(values.map((value) => value.name)) : null),
    [values],
  );
}
