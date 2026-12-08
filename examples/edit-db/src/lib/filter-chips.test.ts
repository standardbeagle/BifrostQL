import { describe, it, expect } from 'vitest';
import { activeColumnFilters, parseQuickSearch, scopeChipParts } from './filter-chips';
import { operatorPhrase } from './filter-operators';
import type { Column, SchemaContextValue, Table } from '../types/schema';

function col(name: string, label: string, paramType = 'Int', extra: Partial<Column> = {}): Column {
    return { name, graphQlName: name, dbName: name, label, paramType, dbType: 'int', isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {}, ...extra } as Column;
}

function table(name: string, label: string, columns: Column[], extra: Partial<Table> = {}): Table {
    return { name, graphQlName: name, dbName: name, label, labelColumn: '', primaryKeys: ['id'], isEditable: true, metadata: {}, columns, multiJoins: [], singleJoins: [], ...extra } as Table;
}

const customers = table('customers', 'Customers', [col('id', 'Id', 'Int', { isPrimaryKey: true }), col('name', 'Name', 'String')], {
    labelColumn: 'name',
    multiJoins: [{ name: 'orders', fieldName: 'orders', sourceColumnNames: ['id'], destinationTable: 'orders', destinationColumnNames: ['customer_id'] }],
});
const orders = table('orders', 'Orders', [col('id', 'Order no', 'Int', { isPrimaryKey: true }), col('customer_id', 'Customer', 'Int')]);
const lines = table('order_lines', 'Order lines', [col('order_id', 'Order', 'Int'), col('line_no', 'Line', 'Int')], { primaryKeys: ['order_id', 'line_no'] });
const schema: SchemaContextValue = {
    loading: false,
    error: null,
    data: [customers, orders, lines],
    findTable: (n) => [customers, orders, lines].find((t) => t.name === n),
};

describe('operatorPhrase', () => {
    it('reads each editor operator in its words, by column kind', () => {
        expect(operatorPhrase('_contains', 'String')).toBe('contains');
        expect(operatorPhrase('_gte', 'Decimal')).toBe('greater or equal');
        expect(operatorPhrase('_gte', 'DateTime')).toBe('on or after');
        expect(operatorPhrase('_lt', 'DateTime!')).toBe('before');
        expect(operatorPhrase('_between', 'Int')).toBe('between');
    });

    it('reads a picked FK row and a boolean as "is", and null tests as "is (not) null"', () => {
        expect(operatorPhrase('_eq', 'Int', { fk: true })).toBe('is');
        expect(operatorPhrase('_fk_tuple', 'Int')).toBe('is');
        expect(operatorPhrase('_eq', 'Boolean')).toBe('is');
        expect(operatorPhrase('_null', 'String', { value: true })).toBe('is null');
        expect(operatorPhrase('_null', 'String', { value: false })).toBe('is not null');
    });

    it('never hides an operator no editor offers', () => {
        expect(operatorPhrase('_nbetween', 'Int')).toBe('nbetween');
    });
});

describe('activeColumnFilters', () => {
    it('keeps only filters that assert a value, in order', () => {
        const filters = [
            { id: 'a', value: { operator: '_eq', value: '' } },
            { id: 'b', value: { operator: '_gt', value: 0 } },
            { id: 'c', value: { operator: '_null', value: true } },
            { id: 'd', value: { operator: '_eq', value: null } },
            { id: 'e', value: { operator: '_eq', value: false } },
        ];
        expect(activeColumnFilters(filters).map((f) => f.id)).toEqual(['b', 'c', 'e']);
    });
});

describe('parseQuickSearch', () => {
    it('reads the filter param quickSearchUrl writes, a BigInt term kept as text', () => {
        expect(parseQuickSearch(JSON.stringify(['name', '_contains', 'acme', 'String']))).toEqual({ column: 'name', operator: '_contains', value: 'acme', paramType: 'String' });
        expect(parseQuickSearch('["id","_eq","9007199254740993","BigInt"]')?.value).toBe('9007199254740993');
    });

    it('gives no chip for an absent, malformed or empty search', () => {
        expect(parseQuickSearch(null)).toBeNull();
        expect(parseQuickSearch('not json')).toBeNull();
        expect(parseQuickSearch('{"a":1}')).toBeNull();
        expect(parseQuickSearch('["name","_contains",""]')).toBeNull();
    });
});

describe('scopeChipParts', () => {
    it('names a drill by the child FK column, and its row by the parent table', () => {
        const parts = scopeChipParts(orders, schema, 'customers');
        expect(parts.columnLabel).toBe('Customer');
        expect(parts.rowTable).toBe(customers);
    });

    it('names a by-key link by the key column, and a composite key by the table', () => {
        expect(scopeChipParts(customers, schema)).toEqual({ columnLabel: 'Id', rowTable: customers });
        expect(scopeChipParts(lines, schema)).toEqual({ columnLabel: 'Order lines', rowTable: lines });
    });

    it('names an unresolved drill parent by its table label', () => {
        expect(scopeChipParts(lines, schema, 'customers')).toEqual({ columnLabel: 'Customers', rowTable: customers });
    });
});
