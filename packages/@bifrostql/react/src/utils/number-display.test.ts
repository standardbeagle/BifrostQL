import { describe, it, expect } from 'vitest';
import {
  formatNumberForDisplay,
  formatCellForDisplay,
  exactNumericScale,
  formatMeasureForDisplay,
} from './number-display';
import * as publicApi from '../index';

// Locale-independent expectations: the reader's locale picks the separators.
const fmt = (n: number, min: number, max: number) =>
  new Intl.NumberFormat(undefined, {
    minimumFractionDigits: min,
    maximumFractionDigits: max,
  }).format(n);

describe('formatNumberForDisplay', () => {
  it('shows padded money text to the cent', () => {
    expect(formatNumberForDisplay('5000.0000')).toBe(fmt(5000, 2, 4));
    expect(formatNumberForDisplay('5000.0000')).not.toBe('5000.0000');
  });

  it('keeps a non-zero digit past the cent', () => {
    expect(formatNumberForDisplay('12.3450')).toBe(fmt(12.345, 2, 4));
  });

  it('uses a declared scale over the text', () => {
    expect(formatNumberForDisplay(5000, { scale: 4 })).toBe(fmt(5000, 2, 4));
    expect(formatNumberForDisplay('7.5', { scale: 0 })).toBe(fmt(8, 0, 0));
  });

  it('formats decimal text exactly, past double precision', () => {
    const big = '9007199254740993.25';
    const out = formatNumberForDisplay(big)!;
    expect(out.replace(/\D/g, '')).toBe('900719925474099325');
  });

  it('formats a bigint exactly', () => {
    expect(formatNumberForDisplay(9007199254740993n)!.replace(/\D/g, '')).toBe(
      '9007199254740993',
    );
  });

  it('returns null for text that is not a number', () => {
    expect(formatNumberForDisplay('abc')).toBeNull();
    expect(formatNumberForDisplay(null)).toBeNull();
    expect(formatNumberForDisplay(Number.NaN)).toBeNull();
  });

  it('formats percent and currency', () => {
    expect(formatNumberForDisplay(0.125, { style: 'percent' })).toBe(
      new Intl.NumberFormat(undefined, {
        style: 'percent',
        maximumFractionDigits: 2,
      }).format(0.125),
    );
    expect(
      formatNumberForDisplay('10', { style: 'currency', currency: 'EUR' }),
    ).toBe(
      new Intl.NumberFormat(undefined, {
        style: 'currency',
        currency: 'EUR',
      }).format(10),
    );
  });
});

describe('formatCellForDisplay', () => {
  it('formats decimal text with a fraction and leaves integers (often keys) alone', () => {
    expect(formatCellForDisplay('5000.0000')).toBe(fmt(5000, 2, 4));
    expect(formatCellForDisplay('1151')).toBe('1151');
    expect(formatCellForDisplay(1151)).toBe('1151');
    expect(formatCellForDisplay('Dayton')).toBe('Dayton');
    expect(formatCellForDisplay(null)).toBe('');
  });

  // R1-05: reports, pivots and dashboards showed raw ISO timestamps while the
  // grid read the same value as a locale date and time.
  it('formats ISO date-time text as the grid does, and leaves other text alone', () => {
    const grid = new Intl.DateTimeFormat(undefined, {
      dateStyle: 'medium',
      timeStyle: 'short',
    });
    expect(formatCellForDisplay('2025-01-01T14:00:00')).toBe(
      grid.format(new Date(2025, 0, 1, 14, 0, 0)),
    );
    expect(formatCellForDisplay('2025-01-01T14:00:00.000Z')).toBe(
      grid.format(new Date(Date.UTC(2025, 0, 1, 14))),
    );
    expect(formatCellForDisplay('2025-01-01')).toBe('2025-01-01');
    expect(formatCellForDisplay('2025-01-01T99:99:99')).toBe(
      '2025-01-01T99:99:99',
    );
    expect(formatCellForDisplay('see 2025-01-01T14:00:00')).toBe(
      'see 2025-01-01T14:00:00',
    );
  });
});

describe('exactNumericScale', () => {
  it.each([
    ['money', undefined, 4],
    ['smallmoney', undefined, 4],
    ['decimal(10,3)', 3, 3],
    ['NUMERIC', undefined, 20],
    ['int', undefined, null],
    ['float', undefined, null],
  ])('%s -> %s', (db, scale, expected) => {
    expect(exactNumericScale(db, scale)).toBe(expected);
  });

  it('is public', () => {
    expect(publicApi.formatNumberForDisplay('1.50')).toBe(fmt(1.5, 2, 2));
    expect(publicApi.exactNumericScale('money')).toBe(4);
  });
});

// CodeQL js/polynomial-redos: each input below backtracked quadratically
// through the old regex (seconds to minutes at this length); the fixed code
// is linear and answers in well under a millisecond. The budget is wide so
// only the quadratic shape can miss it.

describe('exactNumericScale on a long type text', () => {
  it('answers for many ( each followed by a line break in linear time', () => {
    const dbType = '(\n'.repeat(5_000) + '('.repeat(100_000) + '\n';
    const started = performance.now();
    expect(exactNumericScale(dbType)).toBeNull();
    expect(performance.now() - started).toBeLessThan(500);
  });

  it('still reads the base type before the first (', () => {
    expect(exactNumericScale('DECIMAL(10,2)', 2)).toBe(2);
    expect(exactNumericScale('money')).toBe(4);
    expect(exactNumericScale('varchar(10)')).toBeNull();
  });
});

describe('formatMeasureForDisplay', () => {
  // A sum over money arrives as a JSON number (2755.8); the pivot and the grid's
  // group totals showed "2,755.8" beside cells that read "575.00".
  it('reads a sum over an exact numeric column to its cells', () => {
    expect(formatMeasureForDisplay(2755.8, { dbType: 'money' })).toBe(
      fmt(2755.8, 2, 4),
    );
    expect(formatMeasureForDisplay(12.5, { dbType: 'decimal', scale: 2 })).toBe(
      fmt(12.5, 2, 2),
    );
    expect(publicApi.formatMeasureForDisplay(2755.8, { dbType: 'money' })).toBe(
      fmt(2755.8, 2, 4),
    );
  });

  it('leaves counts and inexact columns to the plain number rule', () => {
    expect(formatMeasureForDisplay(2755.8)).toBe(
      formatNumberForDisplay(2755.8),
    );
    expect(formatMeasureForDisplay(7, null)).toBe(formatNumberForDisplay(7));
    expect(formatMeasureForDisplay(47.1, { dbType: 'real' })).toBe(
      formatNumberForDisplay(47.1),
    );
    expect(formatMeasureForDisplay('n/a', { dbType: 'money' })).toBeNull();
  });
});
