import type { RowCapability } from '../hooks/use-bifrost-table.types';

/** What the row's own `_can` says about `action`; `undefined` when it does not. */
export function rowCapability(
  row: unknown,
  action: RowCapability,
): boolean | undefined {
  return (row as { _can?: Partial<Record<RowCapability, boolean>> })._can?.[
    action
  ];
}
