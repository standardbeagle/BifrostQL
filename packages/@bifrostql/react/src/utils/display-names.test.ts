import { describe, it, expect } from 'vitest';
import { humanizeName, humanizeTableName } from './display-names';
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
