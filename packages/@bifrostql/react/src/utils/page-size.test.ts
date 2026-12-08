import { describe, it, expect } from 'vitest';
import { pageSizesUnderCeiling } from './page-size';

const options = [10, 50, 100, 250, 500, 1000];

describe('pageSizesUnderCeiling', () => {
  it('keeps every size at or under the ceiling', () => {
    expect(pageSizesUnderCeiling(options, 10_000)).toEqual({
      sizes: options,
      capped: false,
    });
    expect(pageSizesUnderCeiling(options, 1000)).toEqual({
      sizes: options,
      capped: false,
    });
  });

  it('offers the ceiling in place of the sizes above it', () => {
    expect(pageSizesUnderCeiling(options, 300)).toEqual({
      sizes: [10, 50, 100, 250, 300],
      capped: true,
    });
    expect(pageSizesUnderCeiling(options, 500)).toEqual({
      sizes: [10, 50, 100, 250, 500],
      capped: true,
    });
  });

  it('keeps every size when the ceiling is unknown', () => {
    expect(pageSizesUnderCeiling(options, undefined)).toEqual({
      sizes: options,
      capped: false,
    });
    expect(pageSizesUnderCeiling(options, 0)).toEqual({
      sizes: options,
      capped: false,
    });
  });
});
