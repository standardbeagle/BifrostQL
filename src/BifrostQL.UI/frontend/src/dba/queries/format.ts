import type { DbaColumnSpec, DbaUnit, DbaValue } from '../types';

const BYTE_UNITS = ['B', 'KB', 'MB', 'GB', 'TB'];

/** A statistic in its column's unit, for a table cell or a detail row. Null and missing are blank. */
export function formatStat(value: DbaValue | undefined, unit: DbaUnit): string {
  if (value === null || value === undefined) return '';
  if (typeof value === 'boolean') return value ? 'Yes' : 'No';
  if (unit === 'time' || unit === 'text' || typeof value === 'string') {
    if (unit === 'time' && typeof value === 'string') {
      const at = new Date(value);
      return Number.isNaN(at.getTime()) ? value : at.toLocaleString();
    }
    return String(value);
  }
  switch (unit) {
    case 'ms':
      return value >= 60_000 ? `${(value / 60_000).toFixed(1)} min` : value >= 1000 ? `${(value / 1000).toFixed(2)} s` : `${round(value)} ms`;
    case 'µs':
      return value >= 1000 ? formatStat(value / 1000, 'ms') : `${round(value)} µs`;
    case 'pct':
      return `${round(value)}%`;
    case 'bytes': {
      let unitIndex = 0;
      let v = value;
      while (v >= 1024 && unitIndex < BYTE_UNITS.length - 1) { v /= 1024; unitIndex += 1; }
      return `${unitIndex === 0 ? v : v.toFixed(1)} ${BYTE_UNITS[unitIndex]}`;
    }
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
