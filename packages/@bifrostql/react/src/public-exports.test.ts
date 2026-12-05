import { describe, it, expect, vi, afterEach } from 'vitest';
import * as publicApi from './index';
import { useDbSchema } from './hooks/use-db-schema';

describe('public export helpers', () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('exports rowsToCsv for exports outside the table', () => {
    const { rowsToCsv } = publicApi;
    expect(
      rowsToCsv(
        [{ name: 'Ann, Jr', total: -5 }],
        ['name', 'total'],
        ['Name', 'Total'],
      ),
    ).toBe('Name,Total\n"Ann, Jr",-5');
  });

  it('exports useDbSchema, the hook use-db-schema defines', () => {
    expect(publicApi.useDbSchema).toBe(useDbSchema);
  });

  it('exports the delta save: buildDeltaMutation, buildDeltaVariables and useBifrostDelta', () => {
    expect(publicApi.buildDeltaMutation('lines')).toBe(
      'mutation Delta($delta: lines_delta) { lines(delta: $delta) }',
    );
    expect(
      publicApi.buildDeltaVariables({ deleted: [{ a: 0, b: 1, c: 2 }] }, [
        'a',
        'b',
      ]),
    ).toEqual({ delta: { deleted: [{ a: 0, b: 1 }] } });
    expect(typeof publicApi.useBifrostDelta).toBe('function');
  });

  it('exports neutralizeFormula', () => {
    expect(publicApi.neutralizeFormula('=1+1')).toBe("'=1+1");
  });

  it('exports triggerDownload, which saves the text under the file name', () => {
    const { triggerDownload } = publicApi;
    if (!URL.createObjectURL) {
      (URL as unknown as Record<string, unknown>).createObjectURL = () => '';
      (URL as unknown as Record<string, unknown>).revokeObjectURL = () => {};
    }
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:mock');
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {});
    const click = vi
      .spyOn(HTMLAnchorElement.prototype, 'click')
      .mockImplementation(() => {});

    triggerDownload('a,b', 'report.csv', 'text/csv');

    expect(click).toHaveBeenCalledTimes(1);
    const link = click.mock.contexts[0] as HTMLAnchorElement;
    expect(link.download).toBe('report.csv');
    expect(link.href).toBe('blob:mock');
  });

  it('exports randomUuid, a v4 UUID', () => {
    expect(publicApi.randomUuid()).toMatch(
      /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/,
    );
  });

  it('exports isGraphQLAnswer, true for a server answer and false for no answer', () => {
    const { isGraphQLAnswer, BifrostGraphQLError } = publicApi;
    expect(isGraphQLAnswer(new BifrostGraphQLError([{ message: 'No.' }]))).toBe(
      true,
    );
    expect(isGraphQLAnswer(new TypeError('Failed to fetch'))).toBe(false);
  });

  it('exports useBifrostClient', () => {
    expect(typeof publicApi.useBifrostClient).toBe('function');
  });
});
