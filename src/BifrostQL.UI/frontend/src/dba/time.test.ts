import { describe, expect, it } from 'vitest';
import { formatTimeOfDay, formatTimestamp } from './time';

const pad = (n: number) => String(n).padStart(2, '0');
const localOf = (iso: string) => {
  const at = new Date(iso);
  return `${at.getFullYear()}-${pad(at.getMonth() + 1)}-${pad(at.getDate())} ${pad(at.getHours())}:${pad(at.getMinutes())}`;
};

describe('one timestamp format (H-22)', () => {
  it('shows an instant in the viewer\'s time, and a wall-clock value as written', () => {
    // Explorer sliced the UTC text ("21:28" at a local 15:28); the instant is the viewer's.
    expect(formatTimestamp('2026-12-10T21:28:41.123Z')).toBe(localOf('2026-12-10T21:28:41.123Z'));
    expect(formatTimestamp('2026-12-10T21:28:41+02:00')).toBe(localOf('2026-12-10T21:28:41+02:00'));
    expect(formatTimestamp('2026-12-09T10:04:31')).toBe('2026-12-09 10:04');
    expect(formatTimestamp('2026-12-09 10:04')).toBe('2026-12-09 10:04');
    expect(formatTimestamp('not a time')).toBe('not a time');
    expect(formatTimeOfDay('2026-12-10T21:28:41Z')).toMatch(/^\d{2}:\d{2}:\d{2}$/);
  });

  it('is the only way the pane writes a date', () => {
    const sources = import.meta.glob(['./**/*.{ts,tsx}', '!./**/*.test.{ts,tsx}', '!./time.ts'], { eager: true, query: '?raw', import: 'default' }) as Record<string, string>;
    expect(Object.keys(sources).length).toBeGreaterThan(30);
    const offenders = Object.entries(sources)
      .filter(([, text]) => /\.toLocale(Date|Time)String\(|new Date\([^)]*\)\.toLocaleString\(|\.toISOString\(\)\.slice/.test(text))
      .map(([file]) => file);
    expect(offenders).toEqual([]);
  });
});
