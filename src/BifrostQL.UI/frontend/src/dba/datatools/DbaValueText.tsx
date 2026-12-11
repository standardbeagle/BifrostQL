import type { DbaValue } from '../types';

/** Longer values carry their whole text in a tooltip, since the cell shows three lines at most. */
const TOOLTIP_FROM = 60;

/** Text that reads as the NULL marker ('NULL', 'null'): what a plain-text rendering must quote. */
const READS_AS_NULL = /^null$/i;

/**
 * A data-tool value as plain text, where no styling can mark it (a tooltip, an accessible name,
 * a sentence such as "17 (no matching Products row)" or "a … z"): SQL NULL reads `NULL`, and a
 * text value that reads the same is quoted (`'NULL'`), so the two never look alike. Every other
 * value is its own text. {@link DbaValueText} is the styled counterpart for a cell.
 */
export function dbaValueString(value: DbaValue | undefined): string {
  if (value === null || value === undefined) return 'NULL';
  const text = String(value);
  return READS_AS_NULL.test(text) ? `'${text}'` : text;
}

/**
 * A data-tool cell's value: SQL NULL marked as such (italic, muted, `dba-null`), so the text
 * 'NULL' never looks like it, and long text clamped to three lines (`dba-dt-value`) with the
 * whole value in the tooltip, so one long value cannot blow its column out across the screen.
 * View diff, Duplicates and the Profile's top values share it; plain-text renderings go through
 * {@link dbaValueString}.
 */
export function DbaValueText({ value }: { value: DbaValue | undefined }) {
  if (value === null || value === undefined) return <span className="dba-null">NULL</span>;
  const text = String(value);
  return <span className="dba-dt-value" title={text.length > TOOLTIP_FROM ? text : undefined}>{text}</span>;
}
