import { describe, it, expect } from 'vitest';
import { humanizeName, humanizeTableName, columnLabel } from './display-names';
import * as publicApi from '../index';

describe('humanizeName', () => {
  it.each([
    ['customer_id', 'Customer Id'],
    ['customerId', 'Customer Id'],
    ['dbo.order_details', 'Order Details'],
    ['HTTPStatus', 'Http Status'],
    ['address2Line', 'Address2 Line'],
    ['kebab-case', 'Kebab Case'],
    ['', ''],
  ])('%s -> %s', (raw, label) => {
    expect(humanizeName(raw)).toBe(label);
  });

  it('keeps a tbl prefix on a column name', () => {
    expect(humanizeName('tblRef')).toBe('Tbl Ref');
  });
});

describe('humanizeTableName', () => {
  it.each([
    ['tblStock', 'Stock'],
    ['dbo.tblOrderHdr', 'Order Hdr'],
    ['tbl_stock', 'Stock'],
    ['TBL_STOCK', 'Stock'],
    ['TblCustomer', 'Customer'],
    ['tblx', 'Tblx'],
    ['tbl', 'Tbl'],
    ['order_lines', 'Order Lines'],
  ])('%s -> %s', (raw, label) => {
    expect(humanizeTableName(raw)).toBe(label);
  });

  it('is public, so every client package shares it', () => {
    expect(publicApi.humanizeTableName('tblStock')).toBe('Stock');
    expect(publicApi.humanizeName('customer_id')).toBe('Customer Id');
  });
});

describe('columnLabel', () => {
  it("uses the column's label metadata", () => {
    expect(
      columnLabel({
        dbName: 'order_dt',
        metadata: [
          { key: 'display-format', value: 'date' },
          { key: 'label', value: 'Ordered' },
        ],
      }),
    ).toBe('Ordered');
  });

  it('humanizes the database name without one, or with a blank one', () => {
    expect(columnLabel({ dbName: 'order_dt' })).toBe('Order Dt');
    expect(columnLabel({ dbName: 'order_dt', metadata: [] })).toBe('Order Dt');
    expect(
      columnLabel({
        dbName: 'order_dt',
        metadata: [{ key: 'label', value: '  ' }],
      }),
    ).toBe('Order Dt');
  });

  it('is public', () => {
    expect(
      publicApi.columnLabel({
        dbName: 'qty',
        metadata: [{ key: 'label', value: 'Quantity' }],
      }),
    ).toBe('Quantity');
  });
});
