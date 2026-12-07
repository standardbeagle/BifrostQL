import { afterEach, describe, expect, it, vi } from 'vitest';
import { fetchHealth } from './health';

// UI-028: the welcome footer, the startup-connection check and the health
// poll each fetched /api/health as the app started: three requests per load.
describe('fetchHealth', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  function stubFetch(...answers: Response[]) {
    const fetchMock = vi.fn(async () => answers.shift() ?? new Response('{}'));
    vi.stubGlobal('fetch', fetchMock);
    return fetchMock;
  }

  it('shares one request among callers that ask while it is in flight', async () => {
    const fetchMock = stubFetch(new Response(JSON.stringify({ connected: true, version: '0.4.9' })));

    const answers = await Promise.all([fetchHealth(), fetchHealth(), fetchHealth()]);

    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(answers.map((a) => a.version)).toEqual(['0.4.9', '0.4.9', '0.4.9']);
  });

  it('sends a fresh request once the last one settled', async () => {
    const fetchMock = stubFetch(
      new Response(JSON.stringify({ connected: false })),
      new Response(JSON.stringify({ connected: true })),
    );

    expect((await fetchHealth()).connected).toBe(false);
    expect((await fetchHealth()).connected).toBe(true);
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it('rejects every sharer on a non-2xx answer, then tries again', async () => {
    const fetchMock = stubFetch(new Response('down', { status: 503 }), new Response('{}'));

    const results = await Promise.allSettled([fetchHealth(), fetchHealth()]);

    expect(results.map((r) => r.status)).toEqual(['rejected', 'rejected']);
    await expect(fetchHealth()).resolves.toEqual({});
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });
});
