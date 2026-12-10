import type { DbaValue } from '../types';

/** Longer values carry their whole text in a tooltip, since the cell shows three lines at most. */
const TOOLTIP_FROM = 60;

/**
 * A data-tool cell's value: SQL NULL marked as such (italic, muted, `dba-null`), so the text
 * 'NULL' never looks like it, and long text clamped to three lines (`dba-dt-value`) with the
 * whole value in the tooltip, so one long value cannot blow its column out across the screen.
 * View diff, Duplicates and the Profile's values share it.
 */
export function DbaValueText({ value }: { value: DbaValue | undefined }) {
  if (value === null || value === undefined) return <span className="dba-null">NULL</span>;
  const text = String(value);
  return <span className="dba-dt-value" title={text.length > TOOLTIP_FROM ? text : undefined}>{text}</span>;
}
