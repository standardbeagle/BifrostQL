import { describe, expect, it } from 'vitest';
import type { DbaIndexHealthResponse, DbaRow, DbaValue } from '../types';
import {
  actionLabel,
  filterRows,
  densityHeatmap,
  formatValue,
  fragmentationHistogram,
  joinRows,
  logAxis,
  replaceTableRows,
  sortRows,
  summarize,
  usageHeatmap,
  visibleColumns,
  type IndexHealthRow,
} from './index-health-model';

const row = (id: string, values: Record<string, DbaValue>): DbaRow => ({ ref: { kind: 'index', id }, values: { indexKey: id, ...values } });
const ok = <V,>(data: V) => ({ status: 'ok' as const, data, unavailable: null, partial: [] });

const health = (physical: DbaRow[], usage: DbaRow[]): DbaIndexHealthResponse => ({
  physical: ok({ rows: physical, truncated: false }),
  usage: ok({ rows: usage, truncated: false }),
  overlap: ok([]),
  countersSince: null,
  columns: [
    { key: 'index', label: 'Index', unit: 'text', estimated: null },
    { key: 'pages', label: 'Pages', unit: 'count', estimated: null },
    { key: 'fragmentationPct', label: 'Fragmentation', unit: 'pct', estimated: true },
    { key: 'seeks', label: 'Seeks', unit: 'count', estimated: null },
  ],
});

describe('index health model', () => {
  it('names an action in words', () => {
    expect(['rebuild', 'update-statistics', 'drop-index'].map(actionLabel)).toEqual(['Rebuild', 'Update statistics', 'Drop index']);
  });

  it('joins each index usage onto its physical rows and keeps usage-only indexes', () => {
    const joined = joinRows(health(
      [
        row('ix1', { index: 'ix1', tableId: 't1', pages: 10, badges: 'duplicate', scans: null }),
        { ref: { kind: 'partition', id: 'ix2:p2' }, values: { indexKey: 'ix2', index: 'ix2', tableId: 't1', pages: 3, badges: '' } },
      ],
      [
        row('ix1', { index: 'ix1', reads: 0, writes: 9, scans: 0, unused: true, badges: 'unused' }),
        row('ix2', { index: 'ix2', reads: 4, writes: 0, unused: false, badges: '' }),
        row('ix3', { index: 'ix3', reads: 1, writes: 1, unused: false, badges: '' }),
      ],
    ));

    expect(joined.map((r) => r.ref?.id)).toEqual(['ix1', 'ix2:p2', 'ix3']);
    expect(joined[0].values).toMatchObject({ pages: 10, reads: 0, writes: 9, scans: 0, unused: true, badges: 'duplicate,unused' });
    expect(joined[1].values).toMatchObject({ pages: 3, reads: 4 });
  });

  it('ends a log axis above its largest point, on round values (H-16)', () => {
    // 10 KB of index read 99 times: values are stored +1 so zero plots.
    expect(logAxis(10_000 + 1, 1024)).toEqual({ domain: [1, 1024 ** 2 + 1], ticks: [1, 2, 1025, 1024 ** 2 + 1] });
    expect(logAxis(99 + 1, 10)).toEqual({ domain: [1, 101], ticks: [1, 2, 11, 101] });
    // A point exactly on a round value still has room above it.
    expect(logAxis(1024 + 1, 1024).domain[1]).toBeGreaterThan(1025);
    expect(logAxis(1, 10)).toEqual({ domain: [1, 2], ticks: [1, 2] });
  });

  it('counts the kept twin of a duplicate pair as overlapping too (H-15)', () => {
    const rows = joinRows(health([row('a', { badges: 'duplicate (keep)' }), row('b', { badges: 'duplicate' })], []));
    expect(filterRows(rows, 'overlap').map((r) => r.ref?.id)).toEqual(['a', 'b']);
  });

  it('filters to what needs attention, the unused and the overlapping', () => {
    const rows = joinRows(health(
      [
        row('a', { recommendedAction: 'rebuild', badges: '' }),
        row('b', { recommendedAction: null, badges: 'redundant' }),
        row('c', { recommendedAction: null, badges: '' }),
      ],
      [row('d', { unused: true, badges: 'unused' })],
    ));
    expect(filterRows(rows, 'attention').map((r) => r.ref?.id)).toEqual(['a', 'b', 'd']);
    expect(filterRows(rows, 'unused').map((r) => r.ref?.id)).toEqual(['d']);
    expect(filterRows(rows, 'overlap').map((r) => r.ref?.id)).toEqual(['b']);
    expect(filterRows(rows, 'all')).toHaveLength(4);
  });

  it('sorts numbers numerically with nulls last in both directions', () => {
    const rows = [{ ref: null, values: { pages: 5 } }, { ref: null, values: { pages: null } }, { ref: null, values: { pages: 40 } }];
    expect(sortRows(rows, 'pages', 'descending').map((r) => r.values.pages)).toEqual([40, 5, null]);
    expect(sortRows(rows, 'pages', 'ascending').map((r) => r.values.pages)).toEqual([5, 40, null]);
  });

  it('shows only the columns some row fills', () => {
    const data = health([row('a', { index: 'a', pages: 1, fragmentationPct: null })], []);
    expect(visibleColumns(data.columns, joinRows(data)).map((c) => c.key)).toEqual(['index', 'pages']);
  });

  it('replaces one table after a heavier rescan and leaves the others', () => {
    const rows = joinRows(health([row('a', { tableId: 't1', pages: 1, reads: 7 }), row('b', { tableId: 't2', pages: 2 })], []));
    const fresh = joinRows(health([row('a', { tableId: 't1', pages: 1, densityPct: 54 })], []));
    const next = replaceTableRows(rows, 't1', fresh);
    expect(next.map((r) => r.ref?.id)).toEqual(['a', 'b']);
    expect(next[0].values).toMatchObject({ densityPct: 54, reads: 7 });
  });

  it('formats by unit and marks estimates', () => {
    expect(formatValue(2048, 'bytes')).toBe('2.00 KiB');
    expect(formatValue(31.25, 'pct', true)).toMatch(/^≈ 31.3 %$/);
    expect(formatValue(null, 'count')).toBe('');
    expect(formatValue(true, 'text')).toBe('yes');
  });

  it('buckets fragmentation for the histogram, 100 % in the last bucket', () => {
    const rows = [5, 0, 99, 100, 31].map((f, i) => ({ ref: null, values: { fragmentationPct: f, pages: i } }));
    const h = fragmentationHistogram(rows);
    expect(h.map((b) => b.indexes)).toEqual([1, 1, 0, 0, 1, 0, 2]);
    expect(h.reduce((s, b) => s + b.indexes, 0)).toBe(5);
  });

  it('builds the usage heatmap: a row per table, busiest first, cells from write-only to read-only', () => {
    const rows = joinRows(health([], [
      row('a', { table: 'dbo.orders', tableId: 't1', index: 'ix_a', reads: 90, writes: 10 }),
      row('b', { table: 'dbo.orders', tableId: 't1', index: 'ix_b', reads: 0, writes: 100 }),
      row('c', { table: 'dbo.tiny', tableId: 't2', index: 'ix_c', reads: 0, writes: 0 }),
    ]));
    const heat = usageHeatmap(rows)!;
    expect(heat.rows.map((r) => r.label)).toEqual(['dbo.orders', 'dbo.tiny']);
    expect(heat.columns).toHaveLength(2);
    expect(heat.cells.find((c) => c.label?.startsWith('ix_a'))?.value).toBeCloseTo(0.8);
    expect(heat.cells.find((c) => c.label?.startsWith('ix_b'))?.value).toBe(-1);
    expect(heat.cells.find((c) => c.label?.startsWith('ix_c'))).toMatchObject({ value: 0, detail: 'not used since the counters started' });
    expect(usageHeatmap(joinRows(health([row('x', { pages: 1 })], [])))).toBeNull();
  });

  it('summarizes indexes once even when they have several partitions', () => {
    const rows: IndexHealthRow[] = [
      { ref: null, values: { indexKey: 'a', sizeBytes: 100, pages: 1, recommendedAction: 'rebuild' } },
      { ref: null, values: { indexKey: 'a', sizeBytes: 50, pages: 2 } },
      { ref: null, values: { indexKey: 'b', unused: true } },
    ];
    expect(summarize(rows, 3)).toEqual({ indexes: 2, attention: 1, unused: 1, overlapGroups: 3, totalBytes: 150, totalPages: 3 });
  });
});

describe('density heatmap', () => {
  it('puts each table on a row, largest first, with a cell per measured index', () => {
    const rows: IndexHealthRow[] = [
      { ref: null, values: { tableId: 't1', table: 'main.small', index: 'small', densityPct: 90, pages: 2, sizeBytes: 8192, fragmentationPct: 0 } },
      { ref: null, values: { tableId: 't2', table: 'main.big', index: 'big', densityPct: 54, pages: 900, sizeBytes: 3686400, fragmentationPct: 99 } },
      { ref: null, values: { tableId: 't2', table: 'main.big', index: 'ix_big', densityPct: 71, pages: 300, sizeBytes: 1228800, partition: 2 } },
      { ref: null, values: { tableId: 't3', table: 'main.unmeasured', index: 'x', densityPct: null } },
    ];
    const heat = densityHeatmap(rows)!;
    expect(heat.rows.map((r) => r.label)).toEqual(['main.big', 'main.small']);
    expect(heat.columns).toHaveLength(2);
    expect(heat.cells.filter((c) => c.row === 't2').map((c) => c.label)).toEqual([
      'big: pages 54 % full',
      'ix_big (partition 2): pages 71 % full',
    ]);
    expect(heat.cells[0].detail).toBe('900 pages, 99 % fragmented');
    expect(densityHeatmap([rows[3]])).toBeNull();
  });
});
