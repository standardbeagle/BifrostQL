import { useMemo } from 'react';
import { useBifrost } from '../use-bifrost';
import { isGraphqlName } from '../../utils/graphql-identifiers';
import {
  SORT_MEMBERS_QUERY,
  readSortMembers,
  type SortMembersAnswer,
} from '../../utils/label-sort';

export { SORT_MEMBERS_QUERY };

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
    () => readSortMembers(values ? { __type: { enumValues: values } } : null),
    [values],
  );
}
