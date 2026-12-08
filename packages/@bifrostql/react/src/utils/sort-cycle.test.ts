import { describe, it, expect } from 'vitest';
import { cycleSort } from './sort-cycle';
import type { SortOption } from '../types';

const a = (direction: 'asc' | 'desc'): SortOption => ({
  field: 'a',
  direction,
});
const b = (direction: 'asc' | 'desc'): SortOption => ({
  field: 'b',
  direction,
});

describe('cycleSort', () => {
  it('cycles a plain click asc, desc, none', () => {
    expect(cycleSort([], 'a', false)).toEqual([a('asc')]);
    expect(cycleSort([a('asc')], 'a', false)).toEqual([a('desc')]);
    expect(cycleSort([a('desc')], 'a', false)).toEqual([]);
  });

  it('makes a plain click the only key, dropping the others', () => {
    expect(cycleSort([a('asc'), b('asc')], 'b', false)).toEqual([b('desc')]);
    expect(cycleSort([a('asc'), b('desc')], 'a', false)).toEqual([a('desc')]);
  });

  it('appends an additive click as the lowest-priority key', () => {
    expect(cycleSort([a('desc')], 'b', true)).toEqual([a('desc'), b('asc')]);
  });

  it('flips an additive click in place, then removes it, keeping the others', () => {
    expect(cycleSort([a('asc'), b('asc')], 'a', true)).toEqual([
      a('desc'),
      b('asc'),
    ]);
    expect(cycleSort([a('desc'), b('asc')], 'a', true)).toEqual([b('asc')]);
  });

  it('leaves its input unchanged', () => {
    const sort = [a('asc'), b('asc')];
    cycleSort(sort, 'a', true);
    cycleSort(sort, 'b', false);
    expect(sort).toEqual([a('asc'), b('asc')]);
  });
});
