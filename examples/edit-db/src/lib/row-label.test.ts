import { describe, it, expect } from 'vitest';
import type { Column, Table } from '../types/schema';
import { labelColumnOf, hasOwnLabel, joinedRowLabel, ownRowLabel } from './row-label';
import { refLabelColumn } from './table-ref';

const col = (name: string, isPrimaryKey = false): Column => ({
  dbName: name, graphQlName: name, name, label: name, paramType: 'String', dbType: 'nvarchar',
  isPrimaryKey, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {},
});
const customers = (labelColumn: string): Table => ({
  dbName: 'customer', graphQlName: 'customer', name: 'customer', label: 'Customer', labelColumn,
  primaryKeys: ['customerId'], isEditable: true, metadata: {}, columns: [col('customerId', true), col('name')],
  multiJoins: [], singleJoins: [],
});

describe('row-label', () => {
  it('reads the label column, falling back to the first key column, never a guessed id', () => {
    expect(labelColumnOf(customers('name'))).toBe('name');
    expect(labelColumnOf(customers(''))).toBe('customerId');
    expect(labelColumnOf({ ...customers(''), primaryKeys: [] })).toBe('customerId');
    // The forms' reference queries resolve the same column.
    expect(refLabelColumn(customers(''))).toBe(labelColumnOf(customers('')));
  });

  it('has a label of its own only when the label column is not a key column', () => {
    expect(hasOwnLabel(customers('name'))).toBe(true);
    expect(hasOwnLabel(customers('customerId'))).toBe(false);
    expect(hasOwnLabel(customers(''))).toBe(false);
    expect(hasOwnLabel(undefined)).toBe(false);
  });

  it('names a grid row by its label column, or leaves it to the key', () => {
    expect(ownRowLabel({ customerId: 8, name: 'Ashgrove School' }, customers('name'))).toBe('Ashgrove School');
    expect(ownRowLabel({ customerId: 8, name: '' }, customers('name'))).toBeUndefined();
    expect(ownRowLabel({ customerId: 8, name: 'Ashgrove School' }, customers('customerId'))).toBeUndefined();
  });

  it('names a joined row by its label alias, or its key when the key is the label', () => {
    expect(joinedRowLabel({ id: 8, label: 'Ashgrove School' }, customers('name'))).toBe('Ashgrove School');
    expect(joinedRowLabel({ id: 8 }, customers('customerId'))).toBe('8');
    expect(joinedRowLabel({ id: 8 }, customers(''))).toBe('8');
  });
});
