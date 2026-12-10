import { describe, expect, it } from 'vitest';
import type { DbaAggregateDelta, DbaCapturedStatement } from '../types';
import {
  buildRows, filterRows, groupFamilies, latencyBucket, latencyGrid, NO_FILTER, parseSavedRecording, SAVED_RECORDING_KIND,
  SAVED_TEXT_CHARS, toSavedRecording,
} from './recording-model';

function ev(seq: number, over: Partial<DbaCapturedStatement> = {}): DbaCapturedStatement {
  return {
    seq, at: new Date(Date.UTC(2026, 11, 9, 10, 0, 0) + seq * 1000).toISOString(), source: 'server', durationUs: 1000, text: `SELECT ${seq}`,
    textTruncated: false, cpuUs: null, logicalReads: null, physicalReads: null, writes: null, rows: null, database: 'shop', user: null,
    app: null, sessionId: null, fingerprint: `f:${seq}`, graphQlPath: null, error: null, sampled: null, correlatedSeq: null,
    rowsExamined: null, noIndexUsed: null, ...over,
  };
}

describe('buildRows', () => {
  it('merges an own statement and the server event that measured it, in either arrival order', () => {
    const own = ev(1, { source: 'api', text: 'SELECT id FROM orders WHERE customer_id = @p0', graphQlPath: 'orders', durationUs: 9000, correlatedSeq: 3, fingerprint: 'f:a' });
    const other = ev(2, { text: 'SELECT 2' });
    const server = ev(3, { text: "exec sp_executesql N'SELECT id FROM orders WHERE customer_id = @p0'", durationUs: 7000, logicalReads: 12, correlatedSeq: 1, fingerprint: 'f:b', app: 'Core .Net SqlClient' });

    for (const events of [[own, other, server], [server, other, own]]) {
      const rows = buildRows(events);
      expect(rows).toHaveLength(2);
      const merged = rows.find((r) => r.merged)!;
      expect(merged.source).toBe('api + server');
      expect(merged.text).toBe(own.text);
      expect(merged.serverText).toBe(server.text);
      expect(merged.graphQlPath).toBe('orders');
      expect(merged.durationUs).toBe(7000);
      expect(merged.ownDurationUs).toBe(9000);
      expect(merged.logicalReads).toBe(12);
      expect(merged.key).toBe(events[0].seq);
      expect(rows.find((r) => !r.merged)!.text).toBe('SELECT 2');
    }
  });

  it('keeps every event on its own row when merging is off, and ignores a partner it never received', () => {
    const own = ev(1, { source: 'console', correlatedSeq: 2 });
    const server = ev(2, { correlatedSeq: 1 });
    expect(buildRows([own, server], false)).toHaveLength(2);
    expect(buildRows([ev(5, { source: 'api', correlatedSeq: 99 })])).toEqual([expect.objectContaining({ merged: false, source: 'api' })]);
  });
});

describe('filterRows', () => {
  const rows = buildRows([
    ev(1, { source: 'api', text: 'SELECT * FROM orders', durationUs: 50_000, app: 'bifrostui' }),
    ev(2, { text: 'UPDATE stock SET n = 1', durationUs: 500, app: 'billing-worker' }),
    ev(3, { source: 'console', text: 'SELECT 1', durationUs: 2_000, error: 'The statement failed.' }),
  ]);

  it('filters by text, application, minimum duration and source side', () => {
    expect(filterRows(rows, { ...NO_FILTER, text: 'ORDERS' }).map((r) => r.key)).toEqual([1]);
    expect(filterRows(rows, { ...NO_FILTER, app: 'billing' }).map((r) => r.key)).toEqual([2]);
    expect(filterRows(rows, { ...NO_FILTER, minDurationMs: 1 }).map((r) => r.key)).toEqual([1, 3]);
    expect(filterRows(rows, { ...NO_FILTER, server: false }).map((r) => r.key)).toEqual([1, 3]);
    expect(filterRows(rows, { ...NO_FILTER, own: false }).map((r) => r.key)).toEqual([2]);
    expect(filterRows(rows, NO_FILTER)).toHaveLength(3);
  });
});

describe('groupFamilies', () => {
  it('groups by fingerprint, ranks by total time and adds the exact counts of the server statistics', () => {
    const rows = buildRows([
      ev(1, { fingerprint: 'f:x', durationUs: 1000 }),
      ev(2, { fingerprint: 'f:x', durationUs: 3000, logicalReads: 4 }),
      ev(3, { fingerprint: 'f:y', durationUs: 10_000, error: 'boom' }),
    ]);
    const aggregates: DbaAggregateDelta[] = [
      { at: '', fingerprint: 'f:x', text: 'SELECT ?', calls: 40, totalTimeUs: 2000, rows: null, blocksHit: null, blocksRead: null, database: null },
      { at: '', fingerprint: 'f:z', text: 'SELECT fast', calls: 900, totalTimeUs: 450, rows: null, blocksHit: null, blocksRead: null, database: null },
    ];
    const families = groupFamilies(rows, aggregates);
    expect(families.map((f) => f.fingerprint)).toEqual(['f:y', 'f:x', 'f:z']);
    const x = families[1];
    expect([x.executions, x.exactExecutions, x.totalUs, x.avgUs, x.maxUs, x.logicalReads]).toEqual([2, 40, 4000, 2000, 3000, 4]);
    expect(families[0].errors).toBe(1);
    expect(families[2]).toMatchObject({ executions: 0, exactExecutions: 900, sources: ['server'] });
  });
});

describe('latency', () => {
  it('buckets durations at the decade edges', () => {
    expect([999, 1000, 9_999, 10_000, 999_999, 1_000_000, 60_000_000].map(latencyBucket)).toEqual([0, 1, 1, 2, 3, 4, 5]);
  });

  it('counts rows per time bucket and duration bucket', () => {
    const rows = buildRows([ev(0, { durationUs: 500 }), ev(1, { durationUs: 500 }), ev(3, { durationUs: 20_000 })]);
    const grid = latencyGrid(rows);
    expect(grid.times).toEqual(['+0 s', '+1 s', '+2 s', '+3 s']);
    expect(grid.counts.map((c) => c.reduce((s, n) => s + n, 0))).toEqual([1, 1, 0, 1]);
    expect(grid.counts[3][2]).toBe(1);
    expect(grid.max).toBe(1);
    expect(latencyGrid([])).toEqual({ times: [], counts: [], max: 0 });
  });
});

describe('saved recordings', () => {
  const base = { startedAt: '2026-12-09T10:00:00Z', stopReason: 'user' as const, dropped: 0, aggregates: [], warnings: [] };

  it('cuts long texts and keeps the newest events until the definition fits the store', () => {
    const events = Array.from({ length: 400 }, (_, i) => ev(i + 1, { text: 'x'.repeat(SAVED_TEXT_CHARS + 50) }));
    const saved = toSavedRecording({ ...base, events }, 200 * 1024);
    expect(new TextEncoder().encode(JSON.stringify(saved)).length).toBeLessThanOrEqual(200 * 1024);
    expect(saved.totalEvents).toBe(400);
    expect(saved.events.length).toBeLessThan(400);
    expect(saved.events.length).toBeGreaterThan(0);
    expect(saved.events[saved.events.length - 1].seq).toBe(400);
    expect(saved.events.every((e) => e.text.length === SAVED_TEXT_CHARS && e.textTruncated)).toBe(true);
  });

  it('round-trips through parseSavedRecording and refuses other saved queries', () => {
    const saved = toSavedRecording({ ...base, events: [ev(1), ev(2, { correlatedSeq: 1 })] });
    const parsed = parseSavedRecording(JSON.parse(JSON.stringify(saved)));
    expect(parsed).toEqual(saved);
    expect(parsed!.kind).toBe(SAVED_RECORDING_KIND);
    expect(parseSavedRecording({ kind: 'bifrost.chart', version: 1 })).toBeNull();
    expect(parseSavedRecording({ ...saved, events: [{ seq: 'x' }] })).toBeNull();
    expect(parseSavedRecording(null)).toBeNull();
  });

  it('fills fields an older save lacks', () => {
    const parsed = parseSavedRecording({ kind: SAVED_RECORDING_KIND, version: 1, startedAt: 'x', events: [{ seq: 1, text: 'SELECT 1', source: 'api', durationUs: 5 }], aggregates: [] });
    expect(parsed!.events[0]).toMatchObject({ correlatedSeq: null, rowsExamined: null, noIndexUsed: null, fingerprint: null });
    expect(parsed!.totalEvents).toBe(1);
  });
});
