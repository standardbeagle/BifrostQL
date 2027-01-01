import { describe, it, expect } from 'vitest';
import {
  humanizeName,
  humanizeTableName,
  columnLabel,
  tableLabels,
  tableTitle,
} from './display-names';
import * as publicApi from '../index';

describe('humanizeName', () => {
  it.each([
    ['customer_id', 'Customer ID'],
    ['customerId', 'Customer ID'],
    ['CUSTOMER_ID', 'Customer ID'],
    ['EmployeeID', 'Employee ID'],
    ['order_ids', 'Order IDs'],
    ['dbo.order_details', 'Order Details'],
    ['HTTPStatus', 'HTTP Status'],
    ['address2Line', 'Address 2 Line'],
    ['kebab-case', 'Kebab Case'],
    ['external_guid', 'External GUID'],
    ['ExternalGuid', 'External GUID'],
    ['row_uuid', 'Row UUID'],
    ['URL', 'URL'],
    ['api_url', 'API URL'],
    ['ApiUrl', 'API URL'],
    ['ip', 'IP'],
    ['client_ipv4', 'Client IPv4'],
    ['ClientIPv6', 'Client IPv6'],
    ['ORDER_DATE', 'Order Date'],
    ['EmployeeNPI', 'Employee NPI'],
    ['Wide001', 'Wide 001'],
    ['identity_code', 'Identity Code'],
    ['idea', 'Idea'],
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
    ['Wide001', 'Wide 001'],
    ['sales.vOpenOrders', 'Open Orders'],
    ['vw_open_orders', 'Open Orders'],
    ['v_open_orders', 'Open Orders'],
    ['vendor', 'Vendor'],
    ['vATRate', 'V AT Rate'],
    ['order_id_map', 'Order ID Map'],
  ])('%s -> %s', (raw, label) => {
    expect(humanizeTableName(raw)).toBe(label);
  });

  it('is public, so every client package shares it', () => {
    expect(publicApi.humanizeTableName('tblStock')).toBe('Stock');
    expect(publicApi.humanizeName('customer_id')).toBe('Customer ID');
  });
});

describe('tableLabels', () => {
  it('adds the schema only to tables whose labels collide', () => {
    expect(
      tableLabels([
        { name: 'Customer', schema: 'dbo' },
        { name: 'Customer', schema: 'sales' },
        { name: 'Order', schema: 'dbo' },
      ]),
    ).toEqual(['Customer (dbo)', 'Customer (sales)', 'Order']);
  });

  it('tells apart tables whose humanized names collide across case and prefixes', () => {
    expect(
      tableLabels([
        { name: 'orders', schema: 'dbo' },
        { name: 'Orders', schema: 'sales' },
      ]),
    ).toEqual(['Orders (dbo)', 'Orders (sales)']);
  });

  it('falls back to the database name when the schema does not tell two apart', () => {
    expect(
      tableLabels([
        { name: 'OpenOrders', schema: 'dbo' },
        { name: 'vOpenOrders', schema: 'dbo' },
      ]),
    ).toEqual([
      'Open Orders (dbo.OpenOrders)',
      'Open Orders (dbo.vOpenOrders)',
    ]);
    expect(
      tableLabels([{ name: 'OpenOrders' }, { name: 'vOpenOrders' }]),
    ).toEqual(['Open Orders (OpenOrders)', 'Open Orders (vOpenOrders)']);
  });

  it('shows a table by its title, and still tells two equal titles apart', () => {
    const title = tableTitle({
      metadata: [{ key: 'title', value: ' Posts ' }],
    });
    expect(title).toBe('Posts');
    expect(
      tableTitle({ metadata: [{ key: 'label', value: 'post_title' }] }),
    ).toBeNull();
    expect(
      tableLabels([{ name: 'wp_posts', title }, { name: 'wp_options' }]),
    ).toEqual(['Posts', 'Wp Options']);
    expect(
      tableLabels([
        { name: 'wp_posts', schema: 'site', title },
        { name: 'wp_2_posts', schema: 'site', title },
      ]),
    ).toEqual(['Posts (site.wp_posts)', 'Posts (site.wp_2_posts)']);
  });

  it('labels one table among a list, and is public', () => {
    const all = [
      { name: 'Customer', schema: 'dbo' },
      { name: 'Customer', schema: 'sales' },
    ];
    expect(publicApi.tableLabel(all[1], all)).toBe('Customer (sales)');
    expect(
      publicApi.tableLabel({ name: 'Customer', schema: 'sales' }, all),
    ).toBe('Customer (sales)');
    expect(publicApi.tableLabels([{ name: 'tblStock' }])).toEqual(['Stock']);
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
