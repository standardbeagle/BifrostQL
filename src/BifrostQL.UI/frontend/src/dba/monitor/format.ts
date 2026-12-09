import type { DbaUnit, DbaValue } from '../types';

const BYTE_UNITS = ['B', 'KiB', 'MiB', 'GiB', 'TiB', 'PiB'];

export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes)) return '–';
  let value = Math.abs(bytes);
  let unit = 0;
  while (value >= 1024 && unit < BYTE_UNITS.length - 1) { value /= 1024; unit += 1; }
  const shown = unit === 0 ? value.toFixed(0) : value >= 100 ? value.toFixed(0) : value >= 10 ? value.toFixed(1) : value.toFixed(2);
  return `${bytes < 0 ? '-' : ''}${shown} ${BYTE_UNITS[unit]}`;
}

export function formatCount(value: number): string {
  if (!Number.isFinite(value)) return '–';
  if (Math.abs(value) >= 100 || Number.isInteger(value)) return Math.round(value).toLocaleString('en-US');
  return value.toLocaleString('en-US', { maximumFractionDigits: Math.abs(value) >= 10 ? 1 : 2 });
}

export function formatMs(ms: number): string {
  if (!Number.isFinite(ms)) return '–';
  const abs = Math.abs(ms);
  if (abs < 1) return `${ms.toFixed(2)} ms`;
  if (abs < 1000) return `${ms.toFixed(abs < 10 ? 1 : 0)} ms`;
  if (abs < 60_000) return `${(ms / 1000).toFixed(1)} s`;
  if (abs < 3_600_000) return `${(ms / 60_000).toFixed(1)} min`;
  return `${(ms / 3_600_000).toFixed(1)} h`;
}

export function formatPct(value: number): string {
  return Number.isFinite(value) ? `${value.toFixed(value >= 99.95 || value < 10 ? 1 : 1)} %` : '–';
}

/** A row-set cell by its column's unit. Null reads as an en dash. */
export function formatValue(value: DbaValue | undefined, unit: DbaUnit): string {
  if (value === null || value === undefined) return '–';
  if (typeof value === 'boolean') return value ? 'yes' : 'no';
  if (typeof value === 'string') {
    if (unit === 'time') {
      const at = new Date(value);
      return Number.isNaN(at.getTime()) ? value : at.toLocaleString();
    }
    return value;
  }
  switch (unit) {
    case 'bytes': return formatBytes(value);
    case 'ms': return formatMs(value);
    case 'µs': return formatMs(value / 1000);
    case 'pct': return formatPct(value);
    default: return formatCount(value);
  }
}

/** A per-second rate of a counter whose name says its unit (bytes, ms), else a plain count. */
export function formatRate(key: string, perSecond: number): string {
  if (/bytes/i.test(key)) return `${formatBytes(perSecond)}/s`;
  return formatCount(perSecond);
}
