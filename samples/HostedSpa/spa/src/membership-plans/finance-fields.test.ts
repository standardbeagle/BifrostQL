import { describe, it, expect } from 'vitest';
import { canRecordAmount, readableFields } from './finance-fields';

const MONEY = ['price_cents', 'amount_cents'];

/** A table as one caller's `_dbSchema` answers it. */
function answered({
  actions = ['read', 'create', 'update', 'delete'],
  unreadable = [] as string[],
  unwritable = [] as string[],
} = {}) {
  return {
    can: (action: string) => actions.includes(action),
    readable: (column: string) => !unreadable.includes(column),
    writable: (column: string) => !unwritable.includes(column),
  };
}

/**
 * The money columns follow the server's answer for the caller, never a
 * permission name of the SPA's own.
 */
describe('finance columns', () => {
  const planColumns = ['name', 'billing_period', 'price_cents', 'is_active'];
  const invoiceColumns = [
    'member_id',
    'amount_cents',
    'issued_on',
    'due_on',
    'status',
  ];

  describe('readableFields', () => {
    it('drops the money columns the server answers as unreadable', () => {
      expect(
        readableFields(planColumns, answered({ unreadable: MONEY })),
      ).toEqual(['name', 'billing_period', 'is_active']);
    });

    it('leaves the list unchanged for a caller who may read them', () => {
      expect(readableFields(planColumns, answered())).toEqual(planColumns);
    });

    it('drops amount_cents from a dues table that withholds it', () => {
      expect(
        readableFields(invoiceColumns, answered({ unreadable: MONEY })),
      ).toEqual(['member_id', 'issued_on', 'due_on', 'status']);
    });

    it('follows the table it is given, not the column name', () => {
      // A plan table may withhold its price while invoices still serve amounts.
      const plans = answered({ unreadable: ['price_cents'] });
      expect(readableFields(['price_cents'], plans)).toEqual([]);
      expect(readableFields(['amount_cents'], plans)).toEqual(['amount_cents']);
    });

    it('keeps a money column the caller may read but not write', () => {
      expect(
        readableFields(invoiceColumns, answered({ unwritable: MONEY })),
      ).toEqual(invoiceColumns);
    });
  });

  describe('canRecordAmount', () => {
    it('is true for a caller who may create a payment with its amount', () => {
      expect(canRecordAmount(answered())).toBe(true);
    });

    it('is false when the amount is not writable', () => {
      expect(
        canRecordAmount(answered({ unwritable: ['amount_cents'] })),
      ).toBe(false);
    });

    it('is false for a caller who may only read', () => {
      expect(canRecordAmount(answered({ actions: ['read'] }))).toBe(false);
    });
  });
});
