import { describe, it, expect } from 'vitest';
import { describeRecordKey, lookupFailure, parseRecordKey } from './record-key';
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

// A-19: Term 99999 on a MySQL SMALLINT (a `Short`) reached the server, which
// refused the variable with "Unable to convert '99999' to 'Short'".
describe('parseRecordKey integer ranges', () => {
    const course: Pick<Table, 'primaryKeys' | 'columns'> = {
        primaryKeys: ['code', 'term'],
        columns: [col('code', 'Course Code', 'String!'), col('term', 'Term', 'Short!')],
    };
    const keyed = (paramType: string) => ({ primaryKeys: ['k'], columns: [col('k', 'Key', paramType)] });

    it('refuses a Short key past 32767 on that column, before any lookup', () => {
        expect(parseRecordKey(course, { code: 'BIO101', term: '99999' }))
            .toMatchObject({ ok: false, column: { name: 'term' }, message: 'Term must be between -32768 and 32767.' });
    });

    it('accepts a Short key inside its range', () => {
        expect(parseRecordKey(course, { code: 'BIO101', term: '2025' })).toEqual({ ok: true, pk: { code: 'BIO101', term: '2025' } });
    });

    it.each([
        ['Byte!', '256', 'Key must be between 0 and 255.'],
        ['Byte!', '-1', 'Key must be between 0 and 255.'],
        ['Short', '-32769', 'Key must be between -32768 and 32767.'],
        ['Int!', '2147483648', 'Key must be between -2147483648 and 2147483647.'],
        ['BigInt!', '9223372036854775808', 'Key must be between -9223372036854775808 and 9223372036854775807.'],
    ])('refuses a %s key of %s', (paramType, text, message) => {
        expect(parseRecordKey(keyed(paramType), { k: text })).toMatchObject({ ok: false, message });
    });

    it.each([
        ['Byte!', '255'],
        ['Short!', '+32767'],
        ['Int!', '-2147483648'],
        ['BigInt!', '9223372036854775807'],
    ])('accepts a %s key at its bound (%s)', (paramType, text) => {
        expect(parseRecordKey(keyed(paramType), { k: text })).toMatchObject({ ok: true });
    });
});

describe('lookupFailure', () => {
    const columns = [col('code', 'Course Code', 'String!'), col('term', 'Term', 'Short!')];

    it("puts a refused key variable on its column, never quoting the server's text", () => {
        const error = { errors: [{ message: "Variable '$pk_term' is invalid. Unable to convert '99999' to 'Short'" }] };
        const failure = lookupFailure(error, columns);
        expect(failure).toEqual({ column: 'term', message: 'Term is not a value this key can hold.' });
        expect(failure.message).not.toMatch(/Variable|Short|convert/);
    });

    it('says the server refused the request for any other GraphQL error', () => {
        expect(lookupFailure({ errors: [{ message: 'Unable to convert x' }] }, columns))
            .toEqual({ message: 'Could not look the row up: the server refused the request.' });
    });

    it('says the lookup failed when there was no GraphQL answer', () => {
        expect(lookupFailure(new Error('Failed to fetch'), columns))
            .toEqual({ message: 'Could not look the row up. Check the connection and try again.' });
    });
});

describe('describeRecordKey', () => {
    it('names each key column with its value', () => {
        expect(describeRecordKey(lines, { order_id: '7', sku: 'A-1' })).toBe('Order Id 7, SKU A-1');
    });
});
