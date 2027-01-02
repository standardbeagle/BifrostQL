import { describe, expect, it, vi } from 'vitest';
import { fetchForeignLabels, FOREIGN_LABEL_BATCH, gridForeignLabelLookup } from './foreign-labels';
import { readGroupingResult } from './grid-grouping';
import type { Column, Table } from '../types/schema';

const col = (name: string, dbType = 'int', paramType = 'Int'): Column => ({
    dbName: name, graphQlName: name, name, label: name, paramType, dbType,
    isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {},
});
const base: Table = {
    dbName: 't', graphQlName: 't', name: 't', label: 'T', labelColumn: 'id',
    primaryKeys: ['id'], isEditable: true, metadata: {}, columns: [col('id')], multiJoins: [], singleJoins: [],
};
const people: Table = { ...base, dbName: 'people', graphQlName: 'people', name: 'people', labelColumn: 'name', columns: [col('id'), col('name', 'nvarchar', 'String')] };
const codes: Table = { ...base, dbName: 'codes', graphQlName: 'codes', name: 'codes', labelColumn: 'code', primaryKeys: ['code'], columns: [col('code', 'nvarchar', 'String')] };
const tickets: Table = {
    ...base, dbName: 'tickets', graphQlName: 'tickets', name: 'tickets',
    columns: [col('id'), col('owner_id'), col('pair_a'), col('pair_b'), col('code', 'nvarchar', 'String')],
    singleJoins: [
        { name: 'owner', fieldName: 'owner', sourceColumnNames: ['owner_id'], destinationTable: 'people', destinationColumnNames: ['id'] },
        { name: 'pair', fieldName: 'pair', sourceColumnNames: ['pair_a', 'pair_b'], destinationTable: 'people', destinationColumnNames: ['a', 'b'] },
        { name: 'code', fieldName: 'code_ref', sourceColumnNames: ['code'], destinationTable: 'codes', destinationColumnNames: ['code'] },
    ],
};
const schema = { findTable: (name: string) => [people, codes].find((table) => table.name === name) };

describe('gridForeignLabelLookup', () => {
    it('reads a labelled single-column FK through its linked table, by the column it references', () => {
        expect(gridForeignLabelLookup(tickets, schema, 'owner_id')).toEqual({ field: 'people', filterType: 'TableFilterpeopleInput', keyColumn: 'id', labelColumn: 'name', tableLabel: 'T', keyType: 'Int' });
    });

    it('has none for a composite FK or a plain column', () => {
        expect(gridForeignLabelLookup(tickets, schema, 'pair_a')).toBeNull();
        expect(gridForeignLabelLookup(tickets, schema, 'pair_b')).toBeNull();
        expect(gridForeignLabelLookup(tickets, schema, 'id')).toBeNull();
    });

    // T-07: a link labelled by its key had no lookup, so a grouped bucket on a
    // key no row has read as a bare key.
    it('reads a link labelled by its key through the key itself', () => {
        expect(gridForeignLabelLookup(tickets, schema, 'code')).toEqual({ field: 'codes', filterType: 'TableFiltercodesInput', keyColumn: 'code', labelColumn: 'code', tableLabel: 'T', keyType: 'String' });
    });
});

describe('fetchForeignLabels', () => {
    const lookup = { field: 'people', filterType: 'TableFilterpeopleInput', keyColumn: 'id', labelColumn: 'name' };
    const names: Record<string, string> = { 1: 'Ada', 2: 'Grace', 3: 'Grace', 4: '' };
    const fetcher = () => ({ query: vi.fn(async (_query: string, variables?: Record<string, unknown>): Promise<never> => {
        const keys = (variables!.filter as { id: { _in: unknown[] } }).id._in;
        return { people: { data: keys.filter((key) => String(key) in names).map((key) => ({ key, label: names[String(key)] })) } } as never;
    }) });

    it('reads each distinct key once, in $filter, never in the document', async () => {
        const live = fetcher();
        await fetchForeignLabels(live, lookup, [1, 2, 1, null, '', 2]);
        expect(live.query).toHaveBeenCalledTimes(1);
        const [query, variables] = live.query.mock.calls[0];
        expect(query).toBe('query ForeignLabels($filter: TableFilterpeopleInput, $limit: Int) { people(filter: $filter, limit: $limit) { data { key: id label: name } } }');
        expect(variables).toEqual({ filter: { id: { _in: [1, 2] } }, limit: 2 });
    });

    it('tells two rows with one label apart by key, and leaves out a row with no label', async () => {
        const labels = await fetchForeignLabels(fetcher(), lookup, [1, 2, 3, 4]);
        expect([...labels]).toEqual([['1', 'Ada'], ['2', 'Grace (#2)'], ['3', 'Grace (#3)']]);
    });

    // T-07: a key no row has (5) was left out like a row with an empty label
    // (4), so a bucket, pivot row or bar showed a bare 5 that read as a real row.
    it('marks a key no row has as matching nothing, apart from a row with no label', async () => {
        const labels = await fetchForeignLabels(fetcher(), { ...lookup, tableLabel: 'People' }, [1, 4, 5]);
        expect([...labels]).toEqual([['1', 'Ada'], ['5', '5 (no matching People row)']]);
    });

    it('matches a key in another case (a GUID, a case-insensitive collation), and names the field without a table label', async () => {
        const live = { query: vi.fn(async (): Promise<never> => ({ people: { data: [{ key: 'ABC', label: 'Ada' }] } }) as never) };
        expect([...await fetchForeignLabels(live, lookup, ['abc', 'xyz'])]).toEqual([['ABC', 'Ada'], ['xyz', 'xyz (no matching people row)']]);
    });

    it('labels no found key when the label is the key, and still marks a key no row has', async () => {
        const live = { query: vi.fn(async (): Promise<never> => ({ codes: { data: [{ key: 'A', label: 'A' }] } }) as never) };
        const labels = await fetchForeignLabels(live, { field: 'codes', filterType: 'TableFiltercodesInput', keyColumn: 'code', labelColumn: 'code', tableLabel: 'Codes' }, ['A', 'Z']);
        expect([...labels]).toEqual([['Z', 'Z (no matching Codes row)']]);
    });

    it('marks nothing when the answer carries no rows list (a refused read)', async () => {
        const live = { query: vi.fn(async (): Promise<never> => ({ people: null }) as never) };
        expect((await fetchForeignLabels(live, lookup, [5])).size).toBe(0);
    });

    it('batches past the parameter budget', async () => {
        const live = fetcher();
        await fetchForeignLabels(live, lookup, Array.from({ length: FOREIGN_LABEL_BATCH + 1 }, (_, index) => index));
        expect(live.query.mock.calls.map(([, variables]) => (variables as { limit: number }).limit)).toEqual([FOREIGN_LABEL_BATCH, 1]);
    });

    it('refuses a name that is not a GraphQL name', async () => {
        const live = fetcher();
        expect((await fetchForeignLabels(live, { ...lookup, labelColumn: 'name } }' }, [1])).size).toBe(0);
        expect(live.query).not.toHaveBeenCalled();
    });
});

// T-02's sibling in the grid: grouping by a foreign key listed its buckets as ids.
describe('grouped buckets of a foreign key', () => {
    const owner = tickets.columns.find((column) => column.name === 'owner_id')!;
    const request = { groupBy: owner, sumBy: null, sort: { field: 'key' as const, desc: false }, page: 10 };
    const data = { ticketsAggregate: [{ owner_id: 1, _count: 1 }, { owner_id: 2, _count: 2 }, { owner_id: 3, _count: 3 }, { owner_id: null, _count: 4 }] };

    it('carries each bucket label and orders by it, null first, key as the tiebreak', () => {
        const labels = new Map([['1', 'Zed'], ['2', 'Ada'], ['3', 'Ada (#3)']]);
        const { rows } = readGroupingResult(data, tickets, request, labels);
        expect(rows.map((row) => [row.value, row.label])).toEqual([[null, undefined], [2, 'Ada'], [3, 'Ada (#3)'], [1, 'Zed']]);
    });

    it('keeps key order without labels', () => {
        expect(readGroupingResult(data, tickets, request).rows.map((row) => row.value)).toEqual([null, 1, 2, 3]);
    });
});
