import { describe, expect, it } from 'vitest';
import type { DbaSpaceNode } from '../types';
import { breadcrumb, cells, hasFragmentation, heatFill, nodeAt, squarify, toCsv } from './space-model';

const leaf = (name: string, reserved: number, used: number, kind = 'index', frag: number | null = null): DbaSpaceNode => ({
  ref: null, name, kind, reservedBytes: reserved, usedBytes: used, fragmentationPct: frag,
  unusedPct: reserved > 0 ? (100 * (reserved - used)) / reserved : null, children: [],
});

const tree: DbaSpaceNode = {
  ref: null, name: 'shop', kind: 'database', reservedBytes: 1000, usedBytes: 700, fragmentationPct: null, unusedPct: 30,
  children: [
    { ...leaf('dbo', 900, 650, 'schema'), children: [leaf('orders', 600, 500, 'table'), leaf('lines', 300, 150, 'table', 80)] },
    leaf('audit', 100, 50, 'schema'),
  ],
};

describe('space-model', () => {
  it('drills by child index and falls back to the deepest valid prefix', () => {
    expect(nodeAt(tree, [0, 1]).node.name).toBe('lines');
    expect(nodeAt(tree, [0, 7])).toMatchObject({ path: [0] });
    expect(breadcrumb(tree, [0, 1]).map((b) => [b.name, b.path])).toEqual([['shop', []], ['dbo', [0]], ['lines', [0, 1]]]);
  });

  it('cells are largest first with shares and heat by unused share or fragmentation', () => {
    const level = cells(tree.children[0], 'used', 'unused');
    expect(level.map((c) => [c.name, c.value, c.index])).toEqual([['orders', 500, 0], ['lines', 150, 1]]);
    expect(level[0].share).toBeCloseTo(76.9, 1);
    expect(level[1].heat).toBeCloseTo(0.5);
    expect(cells(tree.children[0], 'reserved', 'fragmentation')[1].heat).toBeCloseTo(0.8);
    expect(cells(tree, 'reserved', 'unused')[0].drillable).toBe(true);
    expect(hasFragmentation(tree.children[0])).toBe(true);
    expect(hasFragmentation(tree)).toBe(false);
  });

  it('heat maps to theme tokens only', () => {
    expect(heatFill(null)).toBe('var(--ui-muted)');
    expect(heatFill(0.25)).toBe('color-mix(in srgb, var(--accent-danger) 25%, var(--accent-action))');
  });

  it('squarify tiles the box exactly, one rect per positive value, none for zero', () => {
    const values = [600, 300, 60, 30, 10, 0];
    const box = { x: 0, y: 0, w: 400, h: 200 };
    const rects = squarify(values, box);
    expect(rects[5]).toBeNull();
    const area = rects.reduce((s, r) => s + (r ? r.w * r.h : 0), 0);
    expect(area).toBeCloseTo(400 * 200, 3);
    rects.slice(0, 5).forEach((r, i) => {
      expect(r!.w * r!.h).toBeCloseTo((values[i] / 1000) * 400 * 200, 3);
      expect(r!.x).toBeGreaterThanOrEqual(-1e-9);
      expect(r!.x + r!.w).toBeLessThanOrEqual(400 + 1e-6);
      expect(r!.y + r!.h).toBeLessThanOrEqual(200 + 1e-6);
    });
    expect(squarify([], box)).toEqual([]);
  });

  it('exports the level as CSV, quoting names with commas', () => {
    const csv = toCsv([{ ...cells(tree.children[0], 'reserved', 'unused')[0], name: 'a,b' }]);
    expect(csv.split('\n')[0]).toBe('name,kind,reserved_bytes,used_bytes,unused_pct,fragmentation_pct');
    expect(csv.split('\n')[1]).toMatch(/^"a,b",table,600,500,16\.6/);
  });
});
