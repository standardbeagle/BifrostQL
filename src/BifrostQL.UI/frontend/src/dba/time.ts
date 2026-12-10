/**
 * The one timestamp format of the DBA pane: `YYYY-MM-DD HH:mm` in the viewer's time, and
 * `HH:mm:ss` where only the time of day is shown. Explorer showed UTC with no zone marker, Index
 * health and Queries the locale's format, and the Advisor raw ISO (H-22). Import these; do not
 * format a date another way.
 *
 * A value with a zone (`Z`, `+02:00`) is an instant and is shown in the viewer's time. A value
 * without one is the server's wall-clock time (SQL Server `datetime`), which cannot be converted,
 * and is shown as written.
 */
const pad = (n: number) => String(n).padStart(2, '0');

const ISO = /^(\d{4}-\d{2}-\d{2})[T ](\d{2}:\d{2})(?::(\d{2})(?:\.\d+)?)?\s*(Z|[+-]\d{2}:?\d{2})?$/i;

export function formatTimestamp(value: string | Date): string {
  if (value instanceof Date) return local(value);
  const m = ISO.exec(value.trim());
  if (!m) return value;
  if (!m[4]) return `${m[1]} ${m[2]}`;
  const at = new Date(value.trim().replace(' ', 'T'));
  return Number.isNaN(at.getTime()) ? value : local(at);
}

/** The time of day of an instant, `HH:mm:ss` in the viewer's time. */
export function formatTimeOfDay(value: string | number | Date): string {
  const at = value instanceof Date ? value : new Date(value);
  return Number.isNaN(at.getTime()) ? String(value) : `${pad(at.getHours())}:${pad(at.getMinutes())}:${pad(at.getSeconds())}`;
}

function local(at: Date): string {
  return `${at.getFullYear()}-${pad(at.getMonth() + 1)}-${pad(at.getDate())} ${pad(at.getHours())}:${pad(at.getMinutes())}`;
}
