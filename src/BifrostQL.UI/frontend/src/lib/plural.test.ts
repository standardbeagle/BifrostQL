// A-12 (regression of H-21): counts are worded through lib/plural.ts. H-21 fixed
// the Data issues finders with a formatter local to that file, and the profile
// line beside them kept "1 outliers"; the rest of the DBA pane, the query builder
// ("row(s)") and the plan view ("1 rows") had their own fixed plurals.
import { describe, expect, it } from 'vitest';
import { plural, rowCount } from './plural';

describe('plural', () => {
  it('words one and many', () => {
    expect(plural(1, 'outlier')).toBe('1 outlier');
    expect(plural(0, 'outlier')).toBe('0 outliers');
    expect(plural(2, 'row')).toBe('2 rows');
    expect(plural(1, 'index', 'indexes')).toBe('1 index');
    expect(plural(3, 'index', 'indexes')).toBe('3 indexes');
    expect(plural(1.5, 'row')).toBe('1.5 rows');
  });

  it('counts rows for the SQL console and the query builder', () => {
    expect(rowCount(1)).toBe('1 row');
    expect(rowCount(0)).toBe('0 rows');
    expect(rowCount(1000)).toBe('1,000 rows');
  });
});

describe('count labels go through the one formatter', () => {
  const sources = import.meta.glob(
    ['../dba/**/*.{ts,tsx}', '../designer/**/*.{ts,tsx}', '../forms/**/*.{ts,tsx}', '../erd/**/*.{ts,tsx}', '../SqlConsole.tsx', '../ResultGrid.tsx', '!../**/*.test.{ts,tsx}'],
    { eager: true, query: '?raw', import: 'default' },
  ) as Record<string, string>;

  it('scans the sources it means to', () => {
    expect(Object.keys(sources)).toContain('../dba/dataissues/DataIssuesView.tsx');
    expect(Object.keys(sources)).toContain('../designer/QueryBuilderPane.tsx');
    expect(Object.keys(sources)).toContain('../SqlConsole.tsx');
  });

  it('writes no "(s)" count label', () => {
    // A lowercase word after a space, tag or quote: "row(s)", not a call such as onCreate(s) or .test(s).
    const hits = Object.entries(sources).flatMap(([file, text]) =>
      [...text.matchAll(/(?<=[\s>`"'])[a-z]+\(s\)/g)].map((m) => `${file}: ${text.slice(Math.max(0, m.index! - 30), m.index! + 6)}`));
    expect(hits).toEqual([]);
  });

  it('puts no fixed plural noun after a count expression', () => {
    // `${rows.length} rows`, `{r.eventCount} statements`, `${c.outliers} outliers`,
    // `${formatCount(data.rows.length)} sessions`, `${section.data.rows} rows`.
    // Not a JSX prop (`rows={data.rows} columns=...`): no `=` before the brace.
    const hits = Object.entries(sources).flatMap(([file, text]) =>
      [...text.matchAll(/(?<!=)\{[^{}]*(?:\.length|[cC]ount|[tT]otal[A-Za-z]*|outliers|\.rows)\)?\} +[a-z]+s\b/g)].map((m) => `${file}: ${m[0]}`));
    expect(hits).toEqual([]);
  });
});
