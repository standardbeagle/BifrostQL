import { describe, it, expect, vi, afterEach } from 'vitest';
import * as publicApi from './index';
import { useDbSchema } from './hooks/use-db-schema';
import { QueryClient } from '@tanstack/react-query';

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

  it('exports the insert with files: buildInsertWithFilesMutation and fileContent', async () => {
    expect(publicApi.buildInsertWithFilesMutation('docs')).toBe(
      'mutation InsertWithFiles($detail: docs_insert_with_files) { docs(insertWithFiles: $detail) }',
    );
    expect(await publicApi.fileContent(new File(['x'], 'x.txt'))).toEqual({
      content: 'eA==',
      filename: 'x.txt',
    });
  });

  it('exports the direct upload: uploadDirect, fileContentFromToken and its error', () => {
    expect(typeof publicApi.uploadDirect).toBe('function');
    expect(publicApi.fileContentFromToken('t')).toEqual({ uploadToken: 't' });
    expect(new publicApi.BifrostUploadError(403).status).toBe(403);
  });

  it('exports the cache-key producer and the invalidation rule', () => {
    expect(publicApi.bifrostCacheScope({ endpoint: '/g' })).toBe('/g');
    expect(
      publicApi.bifrostCacheScope({ endpoint: '/g', cacheScope: 'edit-db' }),
    ).toBe('edit-db');
    expect(publicApi.bifrostQueryKey('s', '{ a }', { x: 1 }, 'grid')).toEqual([
      'bifrost',
      's',
      '{ a }',
      { x: 1 },
      'grid',
    ]);
    expect(publicApi.readsOnlySchema('{ _dbSchema { name } }')).toBe(true);
    expect(publicApi.readsOnlySchema('{ users { data { id } } }')).toBe(false);

    const client = new QueryClient();
    const rows = publicApi.bifrostQueryKey('s', '{ users { data { id } } }');
    const schema = publicApi.bifrostQueryKey('s', '{ _dbSchema { name } }');
    const otherScope = publicApi.bifrostQueryKey(
      't',
      '{ users { data { id } } }',
    );
    for (const key of [rows, schema, otherScope]) client.setQueryData(key, 1);
    publicApi.invalidateBifrostQueries(client, 's', ['addresses']);
    expect(client.getQueryState(rows)?.isInvalidated).toBe(true);
    expect(client.getQueryState(schema)?.isInvalidated).toBe(false);
    expect(client.getQueryState(otherScope)?.isInvalidated).toBe(false);
  });

  it('exports the full schema read useDbSchema sends, and its cache key', () => {
    expect(publicApi.DB_SCHEMA_QUERY).toMatch(
      /^query DbSchema \{ _maxQueryRows _dbSchema \{/,
    );
    expect(publicApi.readsOnlySchema(publicApi.DB_SCHEMA_QUERY)).toBe(true);
    expect(publicApi.dbSchemaQueryKey('s', 'u1')).toEqual(
      publicApi.bifrostQueryKey(
        's',
        publicApi.DB_SCHEMA_QUERY,
        undefined,
        'u1',
      ),
    );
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

  it('exports the server grouping builders', () => {
    const request = publicApi.buildGroupingRequest('sales', 'region', {
      maxQueryRows: 3,
    });
    expect(request.query).toBe(
      '{ salesAggregate(groupBy: [region], limit: 3) { region _count } }',
    );
    expect(
      publicApi.readGroupingResult(
        { salesAggregate: [{ region: 'eu', _count: 2 }] },
        request,
      ),
    ).toEqual({
      rows: [{ value: 'eu', count: 2, sum: undefined }],
      truncated: false,
    });
    expect(publicApi.groupingPage(5000)).toBe(publicApi.GROUPING_BUCKET_CAP);
    expect(
      publicApi.buildGroupMemberRequest('sales', 'region', null).variables,
    ).toEqual({ filter: { region: { _null: true } } });
    expect(typeof publicApi.compareGroupingRows).toBe('function');
  });

  it('exports defaultUrlCodec and writeGroupingToUrl for a pluggable URL format', () => {
    const params = new URLSearchParams();
    publicApi.defaultUrlCodec.write({ groupBy: 'region' }, params, 't');
    expect(publicApi.defaultUrlCodec.read(params, 't')).toEqual({
      groupBy: 'region',
    });
    expect(typeof publicApi.writeGroupingToUrl).toBe('function');
  });

  it('exports useBifrostClient', () => {
    expect(typeof publicApi.useBifrostClient).toBe('function');
  });
});

describe('public query builders', () => {
  it('exports the selection, row and drill builders', () => {
    const { buildByIdRequest, buildDrillRequest, fkLabelFields } = publicApi;
    const byId = buildByIdRequest(
      'lines',
      ['a', 'b'],
      { a: 0, b: '9007199254740993' },
      { fields: ['a', ...fkLabelFields('c', 'link', 'id', 'name')] },
    );
    expect(byId.query.replace(/\s+/g, ' ')).toContain(
      'data { a c link { id label: name } }',
    );
    expect(byId.variables.filter).toEqual({
      and: [{ a: { _eq: 0 } }, { b: { _eq: '9007199254740993' } }],
    });
    expect(() => buildDrillRequest('lines', undefined)).toThrow(/unscoped/);
    expect(publicApi.buildRowsByPkRequest('t', 'id', [], ['id'])).toBeNull();
    expect(
      publicApi.buildSingleRowRequest('t', 'id', 0, ['id']).variables,
    ).toEqual({ filter: { id: { _eq: 0 } } });
    expect(
      publicApi.buildSelectionSet([publicApi.multiJoinPreviewField('o', 'id')]),
    ).toBe(
      `o(limit: ${publicApi.MULTI_JOIN_PREVIEW_LIMIT}) { total data { id } }`,
    );
    expect(
      publicApi.gridColumnNames([{ name: 'b', isLargeValue: true }], {
        omitLargeValues: true,
      }),
    ).toEqual([]);
    expect(publicApi.rowKeyFilter('t', 'id', 0)).toEqual({ id: { _eq: 0 } });
    expect(
      publicApi.readDrillPage({ t: { total: 1, data: [] } }, { path: ['t'] })
        .total,
    ).toBe(1);
    expect(publicApi.buildSelection(['id']).text).toBe('id');
  });

  it('exports the per-scalar operators and date-only widening', () => {
    expect(publicApi.filterOperatorsFor('Boolean')).toEqual(
      publicApi.FILTER_MENU_OPERATORS.Boolean,
    );
    expect(publicApi.isFilterOperatorFor('Int', '_contains')).toBe(false);
    expect(
      publicApi.toWireFilter('_eq', '2024-01-02', 'DateTime').operator,
    ).toBe('_between');
    expect(publicApi.dayBoundary('2024-01-02', 'end', 'DateTime')).toBe(
      '2024-01-02T23:59:59.999',
    );
    expect(
      publicApi.widenDateOnlyFilter(
        { d: { _neq: '2024-01-02' } },
        { d: 'DateTime' },
      ),
    ).toEqual({
      d: { _nbetween: ['2024-01-02T00:00:00.000', '2024-01-02T23:59:59.999'] },
    });
  });
});
