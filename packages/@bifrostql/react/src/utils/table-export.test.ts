import { describe, it, expect } from 'vitest';
import {
  escapeCsvValue,
  formatExportValue,
  neutralizeFormula,
  rowsToCsv,
  rowsToTsv,
  rowsToJson,
} from './table-export';

describe('escapeCsvValue', () => {
  it('returns empty string for null and undefined', () => {
    expect(escapeCsvValue(null)).toBe('');
    expect(escapeCsvValue(undefined)).toBe('');
  });

  it('leaves plain values unquoted', () => {
    expect(escapeCsvValue('hello')).toBe('hello');
    expect(escapeCsvValue(42)).toBe('42');
  });

  it('quotes and escapes values containing commas, quotes, or newlines', () => {
    expect(escapeCsvValue('a,b')).toBe('"a,b"');
    expect(escapeCsvValue('say "hi"')).toBe('"say ""hi"""');
    expect(escapeCsvValue('line1\nline2')).toBe('"line1\nline2"');
    expect(escapeCsvValue('carriage\rreturn')).toBe('"carriage\rreturn"');
  });
});

describe('CSV injection (OWASP)', () => {
  it.each(['=1+1', '+cmd', '-2+3', '@SUM(A1)', '\tx', '\rx'])(
    'prefixes %j with a quote so it is read as text',
    (value) => {
      expect(neutralizeFormula(value)).toBe(`'${value}`);
    },
  );

  it('quotes a neutralised cell that also needs CSV quoting', () => {
    expect(escapeCsvValue('=HYPERLINK("http://x","y")')).toBe(
      `"'=HYPERLINK(""http://x"",""y"")"`,
    );
  });

  it('leaves plain numbers and ordinary text alone', () => {
    expect(escapeCsvValue(-5)).toBe('-5');
    expect(escapeCsvValue('+1.5e3')).toBe('+1.5e3');
    expect(escapeCsvValue('a=b')).toBe('a=b');
  });

  it('neutralises formula cells in CSV and TSV exports, headers included', () => {
    const rows = [{ name: '=cmd|"/c calc"!A0', n: -3 }];
    expect(rowsToCsv(rows, ['name', 'n'], ['@head', 'n'])).toBe(
      `'@head,n\n"'=cmd|""/c calc""!A0",-3`,
    );
    expect(rowsToTsv(rows, ['name', 'n'], ['@head', 'n'])).toBe(
      `'@head\tn\n'=cmd|"/c calc"!A0\t-3`,
    );
  });
});

describe('formatExportValue', () => {
  it('prefers a field-specific formatter when present', () => {
    const formatters = {
      price: (v: unknown) => `$${v}`,
    };
    expect(formatExportValue(10, 'price', { price: 10 }, formatters)).toBe(
      '$10',
    );
  });

  it('falls back to String for values without a formatter', () => {
    expect(formatExportValue(5, 'qty', { qty: 5 })).toBe('5');
    expect(formatExportValue(null, 'qty', {})).toBe('');
    expect(formatExportValue(undefined, 'qty', {})).toBe('');
  });
});

describe('rowsToCsv', () => {
  it('builds a header line plus escaped data rows', () => {
    const rows = [
      { id: 1, name: 'Ann' },
      { id: 2, name: 'Bo,b' },
    ];
    const csv = rowsToCsv(rows, ['id', 'name'], ['ID', 'Name']);
    expect(csv).toBe('ID,Name\n1,Ann\n2,"Bo,b"');
  });
});

describe('rowsToTsv', () => {
  it('joins with tabs and replaces embedded tabs with spaces', () => {
    const rows = [{ a: 'x\ty', b: 'z' }];
    const tsv = rowsToTsv(rows, ['a', 'b'], ['A', 'B']);
    expect(tsv).toBe('A\tB\nx y\tz');
  });
});

describe('rowsToJson', () => {
  it('projects only the requested fields, applying formatters', () => {
    const rows = [{ id: 1, secret: 'x', name: 'Ann' }];
    const json = rowsToJson(rows, ['id', 'name'], {
      name: (v: unknown) => String(v).toUpperCase(),
    });
    expect(JSON.parse(json)).toEqual([{ id: 1, name: 'ANN' }]);
  });
});

describe('nested fields in exports', () => {
  it('reads dotted paths in CSV, TSV and JSON', () => {
    const rows = [{ id: 1, client: { name: 'Acme' } }];
    expect(rowsToCsv(rows, ['id', 'client.name'], ['ID', 'Client'])).toBe(
      'ID,Client\n1,Acme',
    );
    expect(rowsToTsv(rows, ['client.name'], ['Client'])).toBe('Client\nAcme');
    expect(JSON.parse(rowsToJson(rows, ['client.name']))).toEqual([
      { 'client.name': 'Acme' },
    ]);
  });
});

// CodeQL js/polynomial-redos: each input below backtracked quadratically
// through the old regex (seconds to minutes at this length); the fixed code
// is linear and answers in well under a millisecond. The budget is wide so
// only the quadratic shape can miss it.

describe('neutralizeFormula on a long digit run', () => {
  it('neutralizes a sign, digits and a letter in linear time', () => {
    const text = '-' + '1'.repeat(100_000) + 'x';
    const started = performance.now();
    expect(neutralizeFormula(text)).toBe(`'${text}`);
    expect(performance.now() - started).toBeLessThan(500);
  });

  it('still leaves plain numbers alone', () => {
    expect(neutralizeFormula('-5')).toBe('-5');
    expect(neutralizeFormula('+12.')).toBe('+12.');
    expect(neutralizeFormula('-.5e3')).toBe('-.5e3');
    expect(neutralizeFormula('=1+1')).toBe("'=1+1");
  });
});
