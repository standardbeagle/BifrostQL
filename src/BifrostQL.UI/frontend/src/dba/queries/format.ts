import { formatBytes } from '../bytes';
import type { DbaColumnSpec, DbaUnit, DbaValue } from '../types';
import { formatTimestamp } from '../time';


/** A statistic in its column's unit, for a table cell or a detail row. Null and missing are blank. */
export function formatStat(value: DbaValue | undefined, unit: DbaUnit): string {
  if (value === null || value === undefined) return '';
  if (typeof value === 'boolean') return value ? 'Yes' : 'No';
  if (unit === 'time' || unit === 'text' || typeof value === 'string') {
    if (unit === 'time' && typeof value === 'string') return formatTimestamp(value);
    return String(value);
  }
  switch (unit) {
    case 'ms':
      return value >= 60_000 ? `${(value / 60_000).toFixed(1)} min` : value >= 1000 ? `${(value / 1000).toFixed(2)} s` : `${round(value)} ms`;
    case 'µs':
      return value >= 1000 ? formatStat(value / 1000, 'ms') : `${round(value)} µs`;
    case 'pct':
      return `${round(value)}%`;
    case 'bytes':
      return formatBytes(value);
    default:
      return Number.isInteger(value) ? value.toLocaleString() : round(value).toLocaleString();
  }
}

function round(v: number): number {
  return Math.abs(v) >= 100 ? Math.round(v) : Math.round(v * 100) / 100;
}

/** Numbers align right in a table; text does not. */
export function isNumericColumn(column: DbaColumnSpec): boolean {
  return column.unit !== 'text' && column.unit !== 'time';
}
