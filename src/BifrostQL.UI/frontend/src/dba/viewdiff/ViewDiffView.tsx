import type { DbaTableFocus } from '../dba-navigation';

/** Foundation-addendum placeholder for slice G2: the raw-vs-API view of one table. */
export function ViewDiffView({ focus }: { focus?: DbaTableFocus | null }) {
  return <div className="dba-view"><p role="note">Raw vs API is not implemented yet{focus ? ` (${focus.table})` : ''}.</p></div>;
}
