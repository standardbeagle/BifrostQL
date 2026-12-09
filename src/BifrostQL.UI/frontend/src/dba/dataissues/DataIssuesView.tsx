import type { DbaTableFocus } from '../dba-navigation';

/** Foundation-addendum placeholder for slice G4: orphans, duplicates and column profiles. */
export function DataIssuesView({ focus }: { focus?: DbaTableFocus | null }) {
  return <div className="dba-view"><p role="note">Data issues are not implemented yet{focus ? ` (${focus.table})` : ''}.</p></div>;
}
