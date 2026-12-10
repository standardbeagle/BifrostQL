import { describe, expect, it } from 'vitest';
import type { DbaMonitorData, DbaMonitorSnapshot, DbaSection } from '../types';
import { advance, EMPTY_MONITOR, fileIo, HISTORY_MS, ioLabelHeader, intervalHitPct, rate, topWaits, waitSeries, waitsOverTime } from './monitor-model';

const ok = (data: Partial<DbaMonitorData>): DbaSection<DbaMonitorData> => ({
  status: 'ok',
  data: { columns: [], rows: [], counters: {}, ...data },
  unavailable: null,
  partial: [],
});

const at = (seconds: number) => new Date(Date.UTC(2026, 11, 9, 10, 0, 0) + seconds * 1000).toISOString();

const snap = (seconds: number, sections: DbaMonitorSnapshot['sections']): DbaMonitorSnapshot => ({ sampledAt: at(seconds), sections });

const waitRow = (waitType: string, waitTimeMsTotal: number, waitsTotal: number) =>
  ({ ref: null, values: { key: waitType, waitType, waitTimeMsTotal, waitsTotal } });

describe('rate', () => {
  it('is the delta per second', () => {
    expect(rate(100, 160, 2)).toBe(30);
  });
  it('is unknown on the first sample, a reset (the counter went down), or no elapsed time', () => {
    expect(rate(undefined, 5, 2)).toBeNull();
    expect(rate(500, 20, 2)).toBeNull();
    expect(rate(5, 9, 0)).toBeNull();
  });
});

describe('advance', () => {
  it('turns cumulative counters into rates and keeps gauges as they are', () => {
    let state = advance(EMPTY_MONITOR, snap(0, { throughput: ok({ counters: { batchRequestsTotal: 1000, userConnections: 7 } }) }));
    expect(state.rates).toEqual({});
    expect(state.series['throughput.userConnections']).toEqual([{ at: Date.parse(at(0)), value: 7 }]);

    state = advance(state, snap(2, { throughput: ok({ counters: { batchRequestsTotal: 1300, userConnections: 9 } }) }));
    expect(state.rates['throughput.batchRequestsTotal']).toBe(150);
    expect(state.rates['throughput.userConnections']).toBeUndefined();
    expect(state.series['throughput.batchRequestsTotal']).toEqual([{ at: Date.parse(at(2)), value: 150 }]);
    expect(state.series['throughput.userConnections'].map((p) => p.value)).toEqual([7, 9]);
  });

  it('restarts a series when its counter resets', () => {
    let state = advance(EMPTY_MONITOR, snap(0, { throughput: ok({ counters: { transactionsTotal: 100 } }) }));
    state = advance(state, snap(1, { throughput: ok({ counters: { transactionsTotal: 110 } }) }));
    state = advance(state, snap(2, { throughput: ok({ counters: { transactionsTotal: 130 } }) }));
    expect(state.series['throughput.transactionsTotal'].map((p) => p.value)).toEqual([10, 20]);

    // The server restarted: the counter fell to 4. No rate for this sample, and the old points go.
    state = advance(state, snap(3, { throughput: ok({ counters: { transactionsTotal: 4 } }) }));
    expect(state.rates['throughput.transactionsTotal']).toBeUndefined();
    expect(state.series['throughput.transactionsTotal']).toBeUndefined();

    state = advance(state, snap(4, { throughput: ok({ counters: { transactionsTotal: 10 } }) }));
    expect(state.series['throughput.transactionsTotal'].map((p) => p.value)).toEqual([6]);
  });

  it('keeps 15 minutes of history', () => {
    let state = advance(EMPTY_MONITOR, snap(0, { cache: ok({ counters: { bufferHitPct: 99 } }) }));
    state = advance(state, snap(60, { cache: ok({ counters: { bufferHitPct: 98 } }) }));
    state = advance(state, snap(HISTORY_MS / 1000 + 30, { cache: ok({ counters: { bufferHitPct: 97 } }) }));
    expect(state.series['cache.bufferHitPct'].map((p) => p.value)).toEqual([98, 97]);
  });

  it('computes per-row rates by key and ranks waits by the delta, not the cumulative total', () => {
    let state = advance(EMPTY_MONITOR, snap(0, { waits: ok({ rows: [waitRow('PAGEIOLATCH_SH', 900_000, 10), waitRow('LCK_M_X', 1_000, 1)] }) }));
    // Before a second sample there are no rates: rank by cumulative time.
    expect(topWaits(state).map((w) => w.waitType)).toEqual(['PAGEIOLATCH_SH', 'LCK_M_X']);

    state = advance(state, snap(2, { waits: ok({ rows: [waitRow('PAGEIOLATCH_SH', 900_010, 11), waitRow('LCK_M_X', 9_000, 5)] }) }));
    const waits = topWaits(state);
    expect(waits.map((w) => [w.waitType, w.value, w.waitsPerSecond])).toEqual([['LCK_M_X', 4000, 2], ['PAGEIOLATCH_SH', 5, 0.5]]);
    expect(state.series[waitSeries('LCK_M_X')].map((p) => p.value)).toEqual([4000]);
  });

  it('leaves out waits that did not wait in the interval and caps the list', () => {
    const rows = Array.from({ length: 14 }, (_, i) => waitRow(`W${i}`, 100 * i, i));
    let state = advance(EMPTY_MONITOR, snap(0, { waits: ok({ rows }) }));
    state = advance(state, snap(1, { waits: ok({ rows: rows.map((r, i) => waitRow(String(r.values.waitType), Number(r.values.waitTimeMsTotal) + (i < 12 ? i * 10 : 0), i)) }) }));
    const waits = topWaits(state);
    expect(waits).toHaveLength(10);
    expect(waits[0].waitType).toBe('W11');
    expect(waits.some((w) => w.waitType === 'W0' || w.waitType === 'W12')).toBe(false);
  });

  it('keeps a wait that is in progress but has not ended, ahead of the finished ones (H-02)', () => {
    const now = (waitType: string, total: number, waitingNow: number, waitingNowMs: number) =>
      ({ ref: null, values: { ...waitRow(waitType, total, 3).values, waitingNow, waitingNowMs } });
    let state = advance(EMPTY_MONITOR, snap(0, { waits: ok({ rows: [waitRow('PAGEIOLATCH_SH', 900, 10), now('LCK_M_X', 50, 1, 12_000)] }) }));
    // The blocked session's wait has not ended: LCK_M_X's total does not move between samples.
    state = advance(state, snap(2, { waits: ok({ rows: [waitRow('PAGEIOLATCH_SH', 950, 11), now('LCK_M_X', 50, 1, 14_000)] }) }));
    const waits = topWaits(state);
    expect(waits.map((w) => [w.waitType, w.waitingNow, w.waitingNowMs])).toEqual([['LCK_M_X', 1, 14_000], ['PAGEIOLATCH_SH', 0, null]]);
  });

  it('ranks sampled waits (Postgres) by the sessions waiting now', () => {
    const state = advance(EMPTY_MONITOR, snap(0, {
      waits: ok({ rows: [
        { ref: null, values: { key: 'IO:DataFileRead', waitType: 'IO:DataFileRead', sessions: 2 } },
        { ref: null, values: { key: 'Lock:transactionid', waitType: 'Lock:transactionid', sessions: 5 } },
      ] }),
    }));
    expect(topWaits(state).map((w) => [w.waitType, w.value, w.sampled])).toEqual([['Lock:transactionid', 5, true], ['IO:DataFileRead', 2, true]]);
    expect(state.series[waitSeries('Lock:transactionid')].map((p) => p.value)).toEqual([5]);
  });

  it('reports I/O per file as bytes per second and average stall per operation', () => {
    const file = (reads: number, readBytes: number, stall: number) => ({
      ref: null,
      values: { key: '5:1', database: 'shop', file: 'shop_data', readsTotal: reads, writesTotal: 0, readBytesTotal: readBytes, writeBytesTotal: 0, readStallMsTotal: stall, writeStallMsTotal: 0, sizeBytes: 1024 },
    });
    let state = advance(EMPTY_MONITOR, snap(0, { io: ok({ rows: [file(100, 8192 * 100, 50)] }) }));
    state = advance(state, snap(2, { io: ok({ rows: [file(140, 8192 * 140, 130)] }) }));
    expect(fileIo(state)).toEqual([{
      key: '5:1', label: 'shop · shop_data', readBytesPerSec: 8192 * 20, writeBytesPerSec: 0,
      avgReadStallMs: 2, avgWriteStallMs: null, sizeBytes: 1024,
    }]);
  });

  it('heads the I/O rows by what names them, not "File" over Postgres backend types (H-14 sibling)', () => {
    const col = (key: string, label: string) => ({ key, label, unit: 'text' as const, estimated: null });
    // pg_stat_io (PostgresMonitor.StatIoColumns) and its per-table fallback (StatioColumns).
    expect(ioLabelHeader([col('backendType', 'Backend'), col('object', 'Object'), col('context', 'Context'), { key: 'readsTotal', label: 'Reads', unit: 'count' as const, estimated: null }]))
      .toBe('Backend · Object · Context');
    expect(ioLabelHeader([col('database', 'Schema'), col('file', 'Table')])).toBe('Schema · Table');
    expect(ioLabelHeader([col('database', 'Database'), col('file', 'File')])).toBe('Database · File');
  });

  it('reads the hit ratio over the interval from hit and read deltas', () => {
    let state = advance(EMPTY_MONITOR, snap(0, { cache: ok({ counters: { blockHitsTotal: 1000, blockReadsTotal: 10 } }) }));
    expect(intervalHitPct(state)).toBeNull();
    state = advance(state, snap(1, { cache: ok({ counters: { blockHitsTotal: 1090, blockReadsTotal: 20 } }) }));
    expect(intervalHitPct(state)).toBe(90);
  });

  it('ignores an unavailable section', () => {
    const state = advance(EMPTY_MONITOR, snap(0, {
      waits: { status: 'unavailable', data: null, unavailable: { code: 'permission', sentence: 'no', remedy: null, feature: 'monitor' }, partial: [] },
    }));
    expect(topWaits(state)).toEqual([]);
    expect(state.series).toEqual({});
  });
});

describe('waits over time', () => {
  it('averages each wait per minute of the window and leaves unsampled minutes empty', () => {
    const now = 10 * HISTORY_MS;
    const state = {
      ...EMPTY_MONITOR,
      series: {
        [waitSeries('LCK_M_X')]: [
          { at: now - HISTORY_MS - 1, value: 999 },
          { at: now - HISTORY_MS + 1_000, value: 10 },
          { at: now - HISTORY_MS + 2_000, value: 30 },
          { at: now - 30_000, value: 5 },
        ],
      },
    };
    const wait = (waitType: string) => ({ waitType, value: 0, sampled: false, waitsPerSecond: null, waitingNow: 0, waitingNowMs: null });
    const waits = [wait('LCK_M_X'), wait('IDLE')];
    const grid = waitsOverTime(state, waits, now);
    expect(grid.rows.map((r) => r.key)).toEqual(['LCK_M_X', 'IDLE']);
    expect(grid.columns).toHaveLength(15);
    expect(grid.columns[0].label).toBe('−15 min');
    const lock = grid.cells.filter((c) => c.row === 'LCK_M_X').map((c) => c.value);
    expect(lock[0]).toBe(20);
    expect(lock[14]).toBe(5);
    expect(lock.slice(1, 14).every((v) => v === null)).toBe(true);
    expect(grid.cells.filter((c) => c.row === 'IDLE').every((c) => c.value === null)).toBe(true);
  });
});
