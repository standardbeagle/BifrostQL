import { describe, it, expect } from 'vitest';
import { cycleGridSort, gridLabelSortLink, gridSortTokens, parseGridSort, serializeGridSort } from './grid-sort';
import type { Column, Table } from '../types/schema';

const col = (name: string, dbType = 'int', paramType = 'Int'): Column => ({
    dbName: name, graphQlName: name, name, label: name, paramType, dbType,
    isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {},
});
const table: Table = {
    dbName: 'posts', graphQlName: 'posts', name: 'posts', label: 'Posts', labelColumn: 'title',
    primaryKeys: ['id'], isEditable: true, metadata: {},
    columns: [col('id'), col('title', 'nvarchar', 'String'), col('body', 'nvarchar(max)', 'String'), col('meta', 'json', 'JSON')],
    multiJoins: [], singleJoins: [],
};

describe('grid sort', () => {
    it('round-trips a multi-column sort through the sort URL value', () => {
        const sorting = [{ id: 'title', desc: true }, { id: 'id', desc: false }];
        expect(serializeGridSort(sorting)).toBe('title:desc,id:asc');
        expect(parseGridSort(serializeGridSort(sorting), table)).toEqual(sorting);
    });

    it('drops unknown, unorderable and repeated columns from a URL sort', () => {
        expect(parseGridSort('nope:asc,body:asc,meta:desc,title:asc,title:desc,bad', table))
            .toEqual([{ id: 'title', desc: false }]);
    });

    it('sends one sort token per key, falling back when none is usable', () => {
        expect(gridSortTokens([{ id: 'title', desc: true }, { id: 'id', desc: false }], table, 'id'))
            .toEqual(['title_desc', 'id_asc']);
        expect(gridSortTokens([{ id: 'body', desc: false }], table, 'id')).toEqual(['id_asc']);
        expect(gridSortTokens([], null, 'id')).toEqual([]);
    });

    it('cycles through react cycleSort on the tanstack shape', () => {
        expect(cycleGridSort([{ id: 'title', desc: false }], 'id', true))
            .toEqual([{ id: 'title', desc: false }, { id: 'id', desc: false }]);
        expect(cycleGridSort([{ id: 'title', desc: false }, { id: 'id', desc: false }], 'id', false))
            .toEqual([{ id: 'id', desc: true }]);
    });
});

describe('grid sort of a foreign-key column by its label', () => {
    const people: Table = { ...table, dbName: 'people', graphQlName: 'people', name: 'people', labelColumn: 'name', columns: [col('id'), col('name', 'nvarchar', 'String')] };
    const codes: Table = { ...table, dbName: 'codes', graphQlName: 'codes', name: 'codes', labelColumn: 'code', primaryKeys: ['code'], columns: [col('code', 'nvarchar', 'String')] };
    const tickets: Table = {
        ...table, dbName: 'tickets', graphQlName: 'tickets', name: 'tickets', labelColumn: 'id',
        columns: [col('id'), col('owner_a'), col('owner_b'), col('code'), col('title', 'nvarchar', 'String')],
        singleJoins: [
            { name: 'owner', fieldName: 'owner', sourceColumnNames: ['owner_a', 'owner_b'], destinationTable: 'people', destinationColumnNames: ['a', 'b'] },
            { name: 'code', fieldName: 'code_ref', sourceColumnNames: ['code'], destinationTable: 'codes', destinationColumnNames: ['code'] },
        ],
    };
    const schema = { findTable: (n: string) => [people, codes].find((t) => t.name === n) };
    const linkFor = (id: string) => gridLabelSortLink(tickets, schema, id);

    it('names the link, the label and every key column of a composite FK', () => {
        expect(linkFor('owner_a')).toEqual({ link: 'owner', labelColumn: 'name', keyColumns: ['owner_a', 'owner_b'] });
        // A member column, a plain column and a link labelled by its key sort by themselves.
        expect(linkFor('owner_b')).toBeNull();
        expect(linkFor('title')).toBeNull();
        expect(linkFor('code')).toBeNull();
    });

    it('sorts by the label member, then the key, without repeating a key', () => {
        const members = new Set(['owner__name_asc', 'owner__name_desc']);
        expect(gridSortTokens([{ id: 'owner_a', desc: true }, { id: 'owner_b', desc: false }, { id: 'title', desc: false }], tickets, 'id', { linkFor, members }))
            .toEqual(['owner__name_desc', 'owner_a_desc', 'owner_b_desc', 'title_asc']);
        // Members unread or without this link: the key order.
        expect(gridSortTokens([{ id: 'owner_a', desc: false }], tickets, 'id', { linkFor, members: null }))
            .toEqual(['owner_a_asc', 'owner_b_asc']);
        expect(gridSortTokens([{ id: 'owner_a', desc: false }], tickets, 'id', { linkFor, members: new Set(['title_asc']) }))
            .toEqual(['owner_a_asc', 'owner_b_asc']);
    });
});
