import { describe, expect, it } from 'vitest';
import * as W from './wire';

/**
 * The TS half of the wire contract (spec 3.4). `tests/BifrostQL.Dba.Test/WireContractTests.cs`
 * writes one canonical response per dba-* kind with the bridge's own JSON options; these facts
 * decode each with the client decoders. Regenerate after a C# contract change with
 * `BIFROST_UPDATE_DBA_FIXTURES=1 dotnet test tests/BifrostQL.Dba.Test`.
 */
const fixtures = import.meta.glob<unknown>('./__fixtures__/wire/*.json', { eager: true, import: 'default' });

const byName = Object.fromEntries(
  Object.entries(fixtures).map(([path, json]) => [path.replace(/^.*\/(.+)\.json$/, '$1'), json]),
);

const EXTRA_DECODERS: Record<string, W.Decoder<unknown>> = {
  'section-unavailable': W.exactCount,
  'section-partial': W.section(W.rowSet),
};

function decoderFor(name: string): W.Decoder<unknown> {
  return (W.KIND_DECODERS as Record<string, W.Decoder<unknown>>)[name] ?? EXTRA_DECODERS[name];
}

describe('dba wire fixtures', () => {
  it('has a fixture for every kind the client decodes', () => {
    expect(Object.keys(byName).sort()).toEqual(expect.arrayContaining(Object.keys(W.KIND_DECODERS)));
  });

  it('has a decoder for every fixture the host wrote', () => {
    for (const name of Object.keys(byName)) expect(decoderFor(name), name).toBeTypeOf('function');
  });

  it.each(Object.keys(byName))('decodes %s', (name) => {
    const decoded = decoderFor(name)(byName[name], name);
    // Decoding copies only known fields; nothing the host sent may be lost or altered.
    expect(decoded).toEqual(byName[name]);
  });

  it('reads the host enums as the strings the client branches on', () => {
    const unavailable = W.exactCount(byName['section-unavailable'], 'f');
    expect(unavailable.status).toBe('unavailable');
    expect(unavailable.unavailable?.code).toBe('notImplemented');
    const poll = W.recordingPoll(byName['dba-recording-poll'], 'f');
    expect(poll.stopReason).toBe('lease');
    const caps = W.capabilities(byName['dba-capabilities'], 'f');
    expect(caps.canWriteDdl).toBe('unknown');
  });
});

describe('dba wire decoders', () => {
  it('refuses a missing field, naming its path', () => {
    const fixture = structuredClone(byName['dba-recording-start']) as Record<string, unknown>;
    delete fixture.startedAt;
    expect(() => W.recordingStart(fixture, 'dba-recording-start')).toThrow(/dba-recording-start\.startedAt/);
  });

  it('refuses an unknown enum value', () => {
    const fixture = structuredClone(byName['section-unavailable']) as { unavailable: { code: string } };
    fixture.unavailable.code = 'gremlins';
    expect(() => W.exactCount(fixture, 'x')).toThrow(W.DbaWireError);
  });

  it('refuses an unavailable section without a reason', () => {
    expect(() => W.exactCount({ status: 'unavailable', data: null, unavailable: null, partial: [] }, 'x')).toThrow(/unavailable/);
  });

  it('ignores a field the host added (contracts grow additively)', () => {
    const fixture = { ...(byName['dba-ddl-apply'] as object), addedLater: 1 };
    expect(W.ddlApply(fixture, 'x')).not.toHaveProperty('addedLater');
  });
});
