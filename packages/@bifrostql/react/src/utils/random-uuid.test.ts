import { describe, it, expect, vi, afterEach } from 'vitest';
import { randomUuid } from './random-uuid';

const real = globalThis.crypto;
const V4 =
  /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;

describe('randomUuid', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it('uses crypto.randomUUID when it is there', () => {
    const randomUUID = vi.fn(() => 'from-random-uuid');
    vi.stubGlobal('crypto', {
      randomUUID,
      getRandomValues: real.getRandomValues.bind(real),
    });

    expect(randomUuid()).toBe('from-random-uuid');
    expect(randomUUID).toHaveBeenCalledTimes(1);
  });

  it('formats getRandomValues bytes as a v4 UUID when randomUUID is missing (non-secure origin)', () => {
    const getRandomValues = vi.fn(real.getRandomValues.bind(real));
    vi.stubGlobal('crypto', { getRandomValues });

    const ids = Array.from({ length: 1000 }, () => randomUuid());

    expect(getRandomValues).toHaveBeenCalledTimes(1000);
    for (const id of ids) expect(id).toMatch(V4);
    expect(new Set(ids).size).toBe(1000);
  });

  it('makes distinct v4-shaped ids with no crypto at all, even many in one tick', () => {
    vi.stubGlobal('crypto', undefined);
    // A frozen clock and a constant Math.random: only the monotonic part can
    // tell the ids apart.
    vi.spyOn(Date, 'now').mockReturnValue(1_765_000_000_000);
    vi.spyOn(Math, 'random').mockReturnValue(0.5);

    const ids = Array.from({ length: 10_000 }, () => randomUuid());

    for (const id of ids) expect(id).toMatch(V4);
    expect(new Set(ids).size).toBe(10_000);
  });
});
