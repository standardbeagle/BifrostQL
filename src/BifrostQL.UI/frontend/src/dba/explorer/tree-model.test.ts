import { describe, expect, it } from 'vitest';
import type { DbaNode, DbaNodeMetrics, DbaTreePage } from '../types';
import {
  ROOT, addPage, emptyTree, expandableSiblings, formatValue, markUnavailable, modelTableFor, setExpanded,
  shareOfParent, sortTree, treeColumns, visibleRows,
} from './tree-model';
import { formatBytes } from '../bytes';

const metrics = (m: Partial<DbaNodeMetrics> = {}): DbaNodeMetrics => ({
  rows: null, rowsEstimated: false, reservedBytes: null, usedBytes: null, dataBytes: null, indexBytes: null, lobBytes: null,
  freeBytes: null, fragmentationPct: null, compression: null, lastUsed: null, ...m,
});

const node = (id: string, name: string, m: Partial<DbaNodeMetrics> = {}, hasChildren = true, kind: DbaNode['ref']['kind'] = 'table'): DbaNode => ({
  ref: { kind, id }, name, hasChildren, metrics: metrics(m), badges: [], disabledReason: null,
});

const page = (nodes: DbaNode[], truncated = false, nextOffset: number | null = null): DbaTreePage => ({
  nodes, columns: [{ key: 'rows', label: 'Rows', unit: 'count', estimated: null }, { key: 'reservedBytes', label: 'Reserved', unit: 'bytes', estimated: null }],
  truncated, nextOffset,
});

describe('tree-model', () => {
  it('flattens expanded levels depth first with aria levels and positions', () => {
    let t = addPage(emptyTree(), ROOT, page([node('srv', 'server', { reservedBytes: 1000 }, true, 'server')]), [], false);
    t = addPage(t, 'srv', page([node('db1', 'shop', { reservedBytes: 600 }, true, 'database'), node('db2', 'hr', { reservedBytes: 400 }, true, 'database')]), [], false);
    t = setExpanded(t, 'srv', true);
    const rows = visibleRows(t);
    expect(rows.map((r) => [r.id, r.level])).toEqual([['srv', 1], ['db1', 2], ['db2', 2]]);
    expect(rows[2]).toMatchObject({ type: 'node', posInSet: 2, setSize: 2, parent: 'srv' });
    expect(shareOfParent(t, 'db1')).toBeCloseTo(60);
  });

  it('a collapsed node hides its loaded children, and a loading level shows one loading row', () => {
    let t = addPage(emptyTree(), ROOT, page([node('a', 'a')]), [], false);
    t = addPage(t, 'a', page([node('a1', 'a1')]), [], false);
    expect(visibleRows(t).map((r) => r.id)).toEqual(['a']);
    t = setExpanded(t, 'a', true);
    expect(visibleRows(t).map((r) => r.id)).toEqual(['a', 'a1']);
    const b = setExpanded(addPage(emptyTree(), ROOT, page([node('b', 'b')]), [], false), 'b', true);
    expect(visibleRows(b, { b: true }).map((r) => r.type)).toEqual(['node', 'loading']);
  });

  it('a truncated level ends with a load-more row; the next page appends', () => {
    let t = addPage(emptyTree(), ROOT, page([node('x', 'x'), node('y', 'y')], true, 2), [], false);
    expect(visibleRows(t)[visibleRows(t).length - 1]).toMatchObject({ type: 'more', nextOffset: 2 });
    expect(visibleRows(t)[0]).toMatchObject({ setSize: -1 });
    t = addPage(t, ROOT, page([node('z', 'z')]), [], true);
    expect(visibleRows(t).map((r) => r.id)).toEqual(['x', 'y', 'z']);
  });

  it('an unavailable level is a notice row under its parent', () => {
    let t = setExpanded(addPage(emptyTree(), ROOT, page([node('db', 'locked', {}, true, 'database')]), [], false), 'db', true);
    t = markUnavailable(t, 'db', { code: 'permission', sentence: 'Your login has no access to this database.', remedy: null, feature: 'tree' });
    expect(visibleRows(t)[1]).toMatchObject({ type: 'notice', level: 2, parent: 'db' });
  });

  it('sorts within each level, nulls last, never moving a child out of its parent', () => {
    let t = addPage(emptyTree(), ROOT, page([node('p', 'p')]), [], false);
    t = addPage(t, 'p', page([node('s', 'small', { rows: 1 }), node('n', 'none'), node('b', 'big', { rows: 9 })]), [], false);
    t = setExpanded(t, 'p', true);
    expect(visibleRows(sortTree(t, { key: 'rows', dir: 'desc' })).map((r) => r.id)).toEqual(['p', 'b', 's', 'n']);
    expect(visibleRows(sortTree(t, { key: 'name', dir: 'asc' })).map((r) => r.id)).toEqual(['p', 'b', 'n', 's']);
    expect(visibleRows(sortTree(t, null)).map((r) => r.id)).toEqual(['p', 's', 'n', 'b']);
  });

  it('merges the columns of open levels and keeps the estimate flag', () => {
    let t = addPage(emptyTree(), ROOT, { ...page([node('a', 'a')]), columns: [{ key: 'reservedBytes', label: 'Reserved', unit: 'bytes', estimated: null }] }, [], false);
    t = addPage(t, 'a', { ...page([node('b', 'b')]), columns: [{ key: 'rows', label: 'Rows', unit: 'count', estimated: true }] }, [], false);
    expect(treeColumns(t).map((c) => c.key)).toEqual(['reservedBytes']);
    t = setExpanded(t, 'a', true);
    expect(treeColumns(t)).toEqual([
      { key: 'reservedBytes', label: 'Reserved', unit: 'bytes', estimated: null },
      { key: 'rows', label: 'Rows', unit: 'count', estimated: true },
    ]);
  });

  it('formats bytes, counts, estimates and times', () => {
    expect(formatBytes(512)).toBe('512 B');
    expect(formatBytes(1536)).toBe('1.50 KiB');
    expect(formatBytes(250 * 1024 * 1024)).toBe('250 MiB');
    expect(formatValue('count', 20000, true)).toBe('≈ 20,000');
    expect(formatValue('bytes', '2048')).toBe('2.00 KiB');
    expect(formatValue('time', '2026-12-09T10:04:31')).toBe('2026-12-09 10:04');
    expect(formatValue('text', null)).toBe('');
  });

  it('finds the model table for open-in-grid by schema and name, ignoring case, and refuses an ambiguous or missing one', () => {
    const tables = [
      { schema: 'dbo', name: 'Orders', graphQlName: 'orders' },
      { schema: 'sales', name: 'Orders', graphQlName: 'sales_orders' },
    ];
    expect(modelTableFor({ schema: 'SALES', name: 'orders' }, tables)?.graphQlName).toBe('sales_orders');
    expect(modelTableFor({ schema: 'audit', name: 'Orders' }, tables)).toBeNull();
    expect(modelTableFor(null, tables)).toBeNull();
  });

  it('`*` expands the collapsed siblings that have children', () => {
    const t = addPage(emptyTree(), ROOT, page([node('a', 'a'), node('b', 'b', {}, false), node('c', 'c')]), [], false);
    expect(expandableSiblings(setExpanded(t, 'a', true), 'a')).toEqual(['c']);
  });
});
