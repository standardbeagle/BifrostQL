import { describe, it, expect } from 'vitest';
import { cycleGridSort, gridSortTokens, parseGridSort, serializeGridSort } from './grid-sort';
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
