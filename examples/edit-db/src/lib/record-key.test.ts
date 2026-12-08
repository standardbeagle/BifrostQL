import { describe, it, expect } from 'vitest';
import { describeRecordKey, parseRecordKey } from './record-key';
import type { Column, Table } from '../types/schema';

const col = (name: string, label: string, paramType: string): Column => ({
    dbName: name, graphQlName: name, name, label, paramType, dbType: 'x',
    isPrimaryKey: true, isIdentity: false, isNullable: false, isReadOnly: false, metadata: {},
});
// Composite key: a BigInt and a string column.
const lines: Pick<Table, 'primaryKeys' | 'columns'> = {
    primaryKeys: ['order_id', 'sku'],
    columns: [col('sku', 'SKU', 'String!'), col('order_id', 'Order Id', 'BigInt!')],
};
const posts: Pick<Table, 'primaryKeys' | 'columns'> = { primaryKeys: ['post_id'], columns: [col('post_id', 'Post Id', 'Int!')] };

describe('parseRecordKey', () => {
    it('reads every column of a composite key in key order, keeping a BigInt exact', () => {
        expect(parseRecordKey(lines, { order_id: ' 9007199254740993 ', sku: 'A-1' }))
            .toEqual({ ok: true, pk: { order_id: '9007199254740993', sku: 'A-1' } });
    });

    it('refuses a missing composite key column instead of guessing', () => {
        const result = parseRecordKey(lines, { order_id: '7' });
        expect(result).toMatchObject({ ok: false, message: 'Enter SKU.' });
    });

    it.each(['2.5', 'abc', '1e3'])('refuses %s for an integer key', (text) => {
        expect(parseRecordKey(posts, { post_id: text })).toMatchObject({ ok: false, message: 'Post Id is a whole number.' });
    });

    it('accepts a whole number for an integer key', () => {
        expect(parseRecordKey(posts, { post_id: '42' })).toEqual({ ok: true, pk: { post_id: '42' } });
    });
});

describe('describeRecordKey', () => {
    it('names each key column with its value', () => {
        expect(describeRecordKey(lines, { order_id: '7', sku: 'A-1' })).toBe('Order Id 7, SKU A-1');
    });
});
