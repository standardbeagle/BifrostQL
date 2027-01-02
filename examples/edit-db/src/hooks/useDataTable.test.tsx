import { describe, expect, it, vi } from 'vitest';
import { render as renderBare, fireEvent } from '@testing-library/react';
import type { ReactElement, ReactNode } from 'react';
import { getMultiJoinRows, getSingleJoinRow, clampPageIndex, getJoinedRowPkValue, getJoinedRowLabel, reconcileColumnFiltersFromUrl, resolveConfiguredSort, getTableColumns, relationHeaderLabel } from './useDataTable';
import type { SchemaContextValue } from '../types/schema';
import { serializeColumnFilters } from '../lib/query-builder';
import { encodeRouteParts } from '../lib/row-id';
import { PathProvider } from '../lib/router';
import type { ColumnFiltersState } from '@tanstack/react-table';
import type { Column, Join, Table } from '../types/schema';

/** Foreign-key cells link through the router, so every cell renders inside one, as in the Editor. */
const render = (cell: ReactElement) => renderBare(cell, { wrapper: ({ children }) => <PathProvider path="/">{children}</PathProvider> });

// The FK cell's hover preview reads through the editor's fetcher; the cell's own
// text is what these facts are about, so the preview renders its trigger only.
vi.mock('../components/fk-cell-popover', () => ({ FkCellPopover: ({ children }: { children: ReactNode }) => <>{children}</> }));

describe('reconcileColumnFiltersFromUrl', () => {
    const cf = (id: string, operator: string, value: unknown): ColumnFiltersState =>
        [{ id, value: { operator, value } }];

    it('deserializes the URL cf param into filter state (back/forward restore)', () => {
        const cfParam = serializeColumnFilters(cf('name', '_contains', 'ann'));
        expect(reconcileColumnFiltersFromUrl([], cfParam)).toEqual(cf('name', '_contains', 'ann'));
    });

    it('clears filters when the URL drops cf (table switch)', () => {
        const prev = cf('name', '_contains', 'ann');
        expect(reconcileColumnFiltersFromUrl(prev, '')).toEqual([]);
    });

    it('returns the SAME reference when state already matches the URL (no loop, no re-render)', () => {
        const prev = cf('age', '_gte', 18);
        const cfParam = serializeColumnFilters(prev);
        expect(reconcileColumnFiltersFromUrl(prev, cfParam)).toBe(prev);
    });

    it('replaces state when the URL cf differs (divergence resolves toward the URL)', () => {
        const prev = cf('name', '_contains', 'old');
        const cfParam = serializeColumnFilters(cf('name', '_contains', 'new'));
        const next = reconcileColumnFiltersFromUrl(prev, cfParam);
        expect(next).not.toBe(prev);
        expect(next).toEqual(cf('name', '_contains', 'new'));
    });

    it('drops stale filters on a table switch even when the column name is shared', () => {
        // useDataTable derives the filters that DRIVE the query from this helper
        // (against the URL cf, the source of truth) during render, not from the
        // lagging reconciled state. On a table switch the URL drops cf, so even a
        // filter on a column name that also exists on the new table (id, name,
        // created_at, ...) must resolve to empty immediately — otherwise it would
        // leak into the new table's query and fire one redundant, wrong fetch
        // before the post-commit effect settled the state.
        const stale = cf('name', '_contains', 'left-over');
        expect(reconcileColumnFiltersFromUrl(stale, '')).toEqual([]);
    });
});

describe('clampPageIndex', () => {
    it('snaps an out-of-range page back to the last valid page ("page 2 of 1")', () => {
        expect(clampPageIndex(1, 1)).toBe(0);
        expect(clampPageIndex(5, 3)).toBe(2);
    });

    it('leaves an in-range page untouched', () => {
        expect(clampPageIndex(0, 1)).toBe(0);
        expect(clampPageIndex(2, 5)).toBe(2);
    });

    it('never returns below zero, even for empty/zero page counts', () => {
        expect(clampPageIndex(3, 0)).toBe(0);
        expect(clampPageIndex(-1, 5)).toBe(0);
    });
});

describe('getMultiJoinRows', () => {
    it('reads aliased multi-join rows from fieldName instead of destinationTable', () => {
        const join: Join = {
            name: 'categories',
            fieldName: 'categories_children',
            sourceColumnNames: ['id'],
            destinationTable: 'categories',
            destinationColumnNames: ['parent_id'],
        };
        const row = {
            id: 1,
            categories: { data: [{ id: 99, name: 'wrong field' }] },
            categories_children: { data: [{ id: 2, name: 'Child' }] },
        };

        expect(getMultiJoinRows(row, join)).toEqual([{ id: 2, name: 'Child' }]);
    });

    it('falls back to destinationTable for legacy metadata without fieldName', () => {
        const join: Join = {
            name: 'orders',
            sourceColumnNames: ['id'],
            destinationTable: 'orders',
            destinationColumnNames: ['user_id'],
        };
        const row = {
            id: 1,
            orders: { data: [{ id: 10 }] },
        };

        expect(getMultiJoinRows(row, join)).toEqual([{ id: 10 }]);
    });
});

describe('getJoinedRowPkValue', () => {
    const tbl = (primaryKeys: string[]): Table => ({
        dbName: 't', graphQlName: 't', name: 't', label: 't', labelColumn: 'name',
        primaryKeys, isEditable: true, metadata: {}, columns: [],
        multiJoins: [], singleJoins: [],
    });

    it('returns the raw single-PK key so the FK popover `_eq` filter matches', () => {
        // FkCellPopover uses this value as the `_eq` variable. A String FK of
        // "US/CA" (or one with a space / "%") route-encoded to "US%2FCA" never
        // matches a stored row, so the popover shows "Record not found".
        expect(getJoinedRowPkValue({ id: 'US/CA' }, tbl(['id']))).toBe('US/CA');
        expect(getJoinedRowPkValue({ id: 'a b' }, tbl(['id']))).toBe('a b');
        expect(getJoinedRowPkValue({ id: '50%' }, tbl(['id']))).toBe('50%');
    });

    it('route-encodes the raw key at the route boundary only', () => {
        // The Link route segment must still carry the encoded form, decoded by
        // parsePkRoute; encodeRouteParts is the one producer of that encoding.
        expect(encodeRouteParts([getJoinedRowPkValue({ id: 'US/CA' }, tbl(['id']))])).toBe('US%2FCA');
        expect(encodeRouteParts([getJoinedRowPkValue({ id: 'x::y' }, tbl(['id']))])).toBe('x%3A%3Ay');
    });

    it('leaves plain numeric ids unchanged (encoding is identity)', () => {
        expect(getJoinedRowPkValue({ id: 42 }, tbl(['id']))).toBe('42');
    });

    it('returns an empty string when the destination table is not in the schema', () => {
        // The `id` key is a GraphQL ALIAS the query builder emits for a single-PK
        // destination -- it only means anything once we know the destination table
        // and that it has one PK column. Without the schema there is no way to
        // know either, so reading `row.id` was a guess that produced a confident
        // link to /undefined/<whatever-happened-to-be-called-id>.
        expect(getJoinedRowPkValue({ id: 42 }, undefined)).toBe('');
    });

    it('returns an empty string for a missing row or null id', () => {
        expect(getJoinedRowPkValue(undefined, tbl(['id']))).toBe('');
        expect(getJoinedRowPkValue({ id: undefined }, tbl(['id']))).toBe('');
    });

    it('builds a composite route via rowIdOf for multi-column PK destinations', () => {
        const row = { region: 'eu/west', code: 7 };
        expect(getJoinedRowPkValue(row, tbl(['region', 'code']))).toBe('eu%2Fwest::7');
    });
});

describe('getSingleJoinRow', () => {
    it('reads an aliased single-join row from fieldName instead of destinationTable', () => {
        // orders carries two FKs to addresses, so the joined objects arrive under
        // billing_address / shipping_address and there is no `addresses` key at
        // all. Reading by destination table found nothing and the grid rendered
        // both address columns as NULL — worse than the raw id it used to show.
        const billing: Join = {
            name: 'addresses',
            fieldName: 'billing_address',
            sourceColumnNames: ['billing_address_id'],
            destinationTable: 'addresses',
            destinationColumnNames: ['address_id'],
        };
        const shipping: Join = {
            name: 'addresses',
            fieldName: 'shipping_address',
            sourceColumnNames: ['shipping_address_id'],
            destinationTable: 'addresses',
            destinationColumnNames: ['address_id'],
        };
        const row = {
            order_id: 2,
            billing_address: { id: 286, label: '8913 Redwood Way' },
            shipping_address: { id: 273, label: '7834 Oak Ave' },
        };

        expect(getSingleJoinRow(row, billing)).toEqual({ id: 286, label: '8913 Redwood Way' });
        expect(getSingleJoinRow(row, shipping)).toEqual({ id: 273, label: '7834 Oak Ave' });
    });

    it('falls back to destinationTable for a join with no alias', () => {
        const join: Join = {
            name: 'customers',
            sourceColumnNames: ['customer_id'],
            destinationTable: 'customers',
            destinationColumnNames: ['customer_id'],
        };
        const row = { order_id: 1, customers: { id: 7, label: 'Scott' } };

        expect(getSingleJoinRow(row, join)).toEqual({ id: 7, label: 'Scott' });
    });

    it('returns undefined when the FK is null', () => {
        const join: Join = {
            name: 'addresses',
            fieldName: 'billing_address',
            sourceColumnNames: ['billing_address_id'],
            destinationTable: 'addresses',
            destinationColumnNames: ['address_id'],
        };

        expect(getSingleJoinRow({ order_id: 1 }, join)).toBeUndefined();
    });
});

describe('resolveConfiguredSort', () => {
    const col = (name: string, dbType = 'int'): Column => ({
        dbName: name, graphQlName: name, name, label: name, paramType: 'Int',
        dbType, isPrimaryKey: name === 'id', isIdentity: false, isNullable: false,
        isReadOnly: false, metadata: {},
    });
    const table = (name: string, columns: Column[]): Table => ({
        dbName: name, graphQlName: name, name, label: name, labelColumn: 'name',
        primaryKeys: ['id'], isEditable: true, metadata: {}, columns,
        multiJoins: [], singleJoins: [],
    });
    const workshops = table('workshops', [col('id'), col('created', 'datetime'), col('notes', 'varbinary')]);

    it('opens every table newest-first from a "*" entry', () => {
        expect(resolveConfiguredSort(workshops, { '*': { column: 'id', desc: true } }))
            .toEqual([{ id: 'id', desc: true }]);
    });

    it('lets a table-specific entry win over "*"', () => {
        expect(resolveConfiguredSort(workshops, {
            '*': { column: 'id', desc: true },
            workshops: { column: 'created', desc: true },
        })).toEqual([{ id: 'created', desc: true }]);
    });

    it('defaults the direction to ascending', () => {
        expect(resolveConfiguredSort(workshops, { workshops: { column: 'created' } }))
            .toEqual([{ id: 'created', desc: false }]);
    });

    it('ignores an entry naming a column the table does not have', () => {
        // A host-wide `created desc` must not error the first query of a table
        // without that column; the hook falls back to its positional default.
        expect(resolveConfiguredSort(workshops, { '*': { column: 'modified', desc: true } })).toEqual([]);
    });

    it('ignores a column that cannot drive an ORDER BY', () => {
        expect(resolveConfiguredSort(workshops, { workshops: { column: 'notes' } })).toEqual([]);
    });

    it('is empty with no table or no config', () => {
        expect(resolveConfiguredSort(null, { '*': { column: 'id' } })).toEqual([]);
        expect(resolveConfiguredSort(workshops, undefined)).toEqual([]);
    });
});

describe('getTableColumns: type-based cell rendering', () => {
    const col = (name: string, paramType: string, metadata: Column['metadata'] = {}): Column => ({
        dbName: name, graphQlName: name, name, label: name, paramType,
        dbType: paramType.startsWith('Boolean') ? 'bit' : 'datetime2', isPrimaryKey: false, isIdentity: false,
        isNullable: !paramType.endsWith('!'), isReadOnly: false, metadata,
    });
    const relative = { 'display-format': 'relative' };
    const table: Table = {
        dbName: 'events', graphQlName: 'events', name: 'events', label: 'events', labelColumn: 'id',
        primaryKeys: ['id'], isEditable: true, metadata: {},
        columns: [col('maybeAt', 'DateTime', relative), col('at', 'DateTime!', relative), col('done', 'Boolean')],
        multiJoins: [], singleJoins: [],
    };
    // Scalar columns never consult the schema; a join column would.
    const columns = getTableColumns(table, {} as SchemaContextValue);
    const def = (id: string) => columns.find((c) => c.id === id)! as unknown as {
        cell: (ctx: { row: { original: Record<string, unknown>; index: number } }) => ReactNode;
        accessorFn: (row: Record<string, unknown>) => unknown;
    };
    const cellText = (id: string, value: unknown) =>
        render(<>{def(id).cell({ row: { original: { [id]: value }, index: 0 } })}</>).container;

    it('honors display-format on a nullable DateTime column exactly as on a NOT NULL one', () => {
        const threeHoursAgo = new Date(Date.now() - 3 * 3600_000).toISOString();
        expect(cellText('maybeAt', threeHoursAgo).textContent).toBe('3 hours ago');
        expect(cellText('at', threeHoursAgo).textContent).toBe('3 hours ago');
    });

    it('sorts and filters a nullable DateTime on its stored value, not localized text', () => {
        expect(def('maybeAt').accessorFn({ maybeAt: '2024-06-15T10:30:00Z' })).toBe('2024-06-15T10:30:00Z');
    });

    // H-29: a stored 0001-01-01 is a value, shown as one: in the column's own
    // format (relative here), with the exact year-1 instant on hover.
    it('shows a year-0001 instant in a nullable DateTime as its value', () => {
        const container = cellText('maybeAt', '0001-01-01T12:00:00');
        expect(container.textContent).not.toBe('unset');
        expect(container.textContent).toMatch(/^[\d,]+ years ago$/);
        expect(container.querySelector('[title]')!.getAttribute('title')).toMatch(/\b1\b/);
    });

    it('renders a Boolean cell as a glyph that still reads as the value', () => {
        const container = cellText('done', false);
        expect(container.querySelector('svg')).not.toBeNull();
        expect(container.querySelector('.sr-only')!.textContent).toBe('false');
    });
});

describe('getTableColumns: large text reads inline and NULL reads NULL (R1-01)', () => {
    const lob = (name: string, dbType: string): Column => ({
        dbName: name, graphQlName: name, name, label: name, paramType: 'String', dbType,
        isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {}, isLargeValue: true,
    });
    const table: Table = {
        dbName: 'customers', graphQlName: 'customers', name: 'customers', label: 'Customers', labelColumn: 'id',
        primaryKeys: ['id'], isEditable: true, metadata: {},
        columns: [lob('notes', 'text'), lob('memo', 'longtext'), lob('body', 'nvarchar(max)'), lob('photo', 'longblob')],
        multiJoins: [], singleJoins: [],
    };
    const columns = getTableColumns(table, {} as SchemaContextValue);
    const cell = (id: string, original: Record<string, unknown>) => render(<>{(columns.find((c) => c.id === id)! as unknown as {
        cell: (ctx: { row: { original: Record<string, unknown>; index: number } }) => ReactNode;
    }).cell({ row: { original, index: 0 } })}</>).container;

    // MySQL TEXT/LONGTEXT and SQL Server nvarchar(max) put an italic "content"
    // badge on every row, NULLs included: the grid never selected them.
    it.each(['notes', 'memo', 'body'])('%s shows its text, and NULL as NULL', (id) => {
        expect(cell(id, { [id]: 'Prefers morning deliveries' }).textContent).toContain('Prefers morning deliveries');
        expect(cell(id, { [id]: null }).textContent).toBe('NULL');
    });

    it('control: a large binary value not in the row is "not fetched", never NULL', () => {
        expect(cell('photo', {}).textContent).toBe('content');
    });
});

describe('getTableColumns: a binary value shows its size and an Expand, never its base64 (T-06)', () => {
    // The first bytes of a JPEG, base64: what catalog.ProductMedia.Content printed.
    const JPEG = '/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDA==';
    const bin = (name: string, dbType: string, isLargeValue: boolean): Column => ({
        dbName: name, graphQlName: name, name, label: name, paramType: 'String', dbType,
        isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {}, isLargeValue,
    });
    const table: Table = {
        dbName: 'media', graphQlName: 'media', name: 'media', label: 'Media', labelColumn: 'id',
        primaryKeys: ['id'], isEditable: true, metadata: {},
        columns: [
            // Short binary on every engine that has one: selected with the page.
            bin('checksum', 'varbinary', false), bin('tag', 'binary', false), bin('hash', 'VARBINARY(16)', false),
            // SQL Server VARBINARY(MAX) as the server now names it: large, deferred.
            bin('content', 'varbinary(max)', true),
        ],
        multiJoins: [], singleJoins: [],
    };
    const onExpand = vi.fn();
    const columns = getTableColumns(table, {} as SchemaContextValue, onExpand);
    const cell = (id: string, original: Record<string, unknown>) => render(<>{(columns.find((c) => c.id === id)! as unknown as {
        cell: (ctx: { row: { original: Record<string, unknown>; index: number } }) => ReactNode;
    }).cell({ row: { original, index: 0 } })}</>).container;

    it.each(['checksum', 'tag', 'hash'])('%s shows the byte count with an Expand into the viewer', (id) => {
        const container = cell(id, { [id]: JPEG });
        expect(container.textContent).toBe('43 bytes');
        expect(container.textContent).not.toContain('/9j/');
        const expand = container.querySelector('button[aria-label="Expand content"]');
        expect(expand).not.toBeNull();
        fireEvent.click(expand!);
        expect(onExpand).toHaveBeenLastCalledWith(0, id);
    });

    it('a large binary value is left out of the read and shows the content badge with an Expand', () => {
        const container = cell('content', {});
        expect(container.textContent).toBe('content');
        expect(container.querySelector('button[aria-label="Expand content"]')).not.toBeNull();
    });

    it('NULL still reads NULL', () => {
        expect(cell('checksum', { checksum: null }).textContent).toBe('NULL');
    });
});

describe('getTableColumns: FK filter column', () => {
    const col = (name: string, paramType = 'Int'): Column => ({
        dbName: name, graphQlName: name, name, label: name, paramType, dbType: 'int',
        isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {},
    });
    const tenants: Table = {
        dbName: 'tenant_codes', graphQlName: 'tenant_codes', name: 'tenant_codes', label: 'Codes', labelColumn: 'title',
        primaryKeys: ['tenant_id', 'code'], isEditable: true, metadata: {},
        columns: [col('tenant_id'), col('code', 'String'), col('title', 'String')], multiJoins: [], singleJoins: [],
    };
    const owners: Table = {
        dbName: 'owners', graphQlName: 'owners', name: 'owners', label: 'Owners', labelColumn: 'name',
        primaryKeys: ['uid'], isEditable: true, metadata: {},
        columns: [col('uid'), col('name', 'String')], multiJoins: [], singleJoins: [],
    };
    const byCode: Join = { name: 'tenant_codes', sourceColumnNames: ['tenant_id', 'code'], destinationTable: 'tenant_codes', destinationColumnNames: ['tenant_id', 'code'] } as Join;
    const byOwner: Join = { name: 'owners', sourceColumnNames: ['owner_id'], destinationTable: 'owners', destinationColumnNames: ['uid'] } as Join;
    const items: Table = {
        dbName: 'items', graphQlName: 'items', name: 'items', label: 'Items', labelColumn: 'id',
        primaryKeys: ['id'], isEditable: true, metadata: {},
        columns: [col('id'), col('tenant_id'), col('code', 'String'), col('owner_id')],
        multiJoins: [], singleJoins: [byCode, byOwner],
    };
    const schema = { findTable: (name: string) => (name === 'tenant_codes' ? tenants : name === 'owners' ? owners : undefined) } as unknown as SchemaContextValue;
    const meta = (id: string) => (getTableColumns(items, schema).find((c) => c.id === id)!.meta as Record<string, unknown>);

    it('offers no FK dropdown on a composite FK, whose options would list one column of the tuple', () => {
        // The dropdown projected `id: tenant_id` and filtered on tenant_id alone.
        expect(meta('tenant_id').joinFkColumn).toBeUndefined();
        expect(meta('code').joinFkColumn).toBeUndefined();
        expect(meta('tenant_id').isCompositeFk).toBe(true);
    });

    it('gives a composite FK anchor every column pair for the tuple filter, and members none', () => {
        expect(meta('tenant_id').fkSourceColumns).toEqual(['tenant_id', 'code']);
        expect(meta('tenant_id').fkDestinationColumns).toEqual(['tenant_id', 'code']);
        expect(meta('code').fkSourceColumns).toBeUndefined();
        expect(meta('owner_id').fkSourceColumns).toBeUndefined();
    });

    it('points a single-column FK dropdown at the destination column it references', () => {
        expect(meta('owner_id').joinFkColumn).toBe('uid');
    });
});

describe('FK cell text when the destination is labelled by its own key', () => {
    // `dbo.SalesOrder { label: OrderId }`: the grid query selects the key once
    // (`id: OrderId`) and no `label` alias, so the cell must read the key.
    const col = (name: string, isPrimaryKey = false): Column => ({
        dbName: name, graphQlName: name, name, label: name, paramType: 'Int', dbType: 'int',
        isPrimaryKey, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {},
    });
    const orders: Table = {
        dbName: 'salesOrder', graphQlName: 'salesOrder', name: 'salesOrder', label: 'Sales Order', labelColumn: 'orderId',
        primaryKeys: ['orderId'], isEditable: true, metadata: {}, columns: [col('orderId', true), col('status')],
        multiJoins: [], singleJoins: [],
    };
    const byOrder = { name: 'salesOrder', fieldName: 'salesOrder', sourceColumnNames: ['orderId'], destinationTable: 'salesOrder', destinationColumnNames: ['orderId'] } as unknown as Join;
    const lines: Table = {
        dbName: 'orderLine', graphQlName: 'orderLine', name: 'orderLine', label: 'Order Line', labelColumn: 'orderLineId',
        primaryKeys: ['orderLineId'], isEditable: true, metadata: {}, columns: [col('orderLineId', true), col('orderId')],
        multiJoins: [], singleJoins: [byOrder],
    };
    const schema = { findTable: (name: string) => (name === 'salesOrder' ? orders : name === 'orderLine' ? lines : undefined) } as unknown as SchemaContextValue;

    it('shows the joined key in the FK cell', () => {
        const def = getTableColumns(lines, schema).find((c) => c.id === 'orderId')! as unknown as {
            cell: (ctx: { row: { original: Record<string, unknown>; index: number } }) => ReactNode;
        };
        const { container } = render(<>{def.cell({ row: { original: { orderLineId: 3, orderId: 7, salesOrder: { id: 7 } }, index: 0 } })}</>);
        expect(container.querySelector('a')?.textContent).toBe('7');
    });

    it('reads a composite key column verbatim, and prefers the label alias when there is one', () => {
        const composite = { ...orders, primaryKeys: ['region', 'orderId'], labelColumn: 'orderId' };
        expect(getJoinedRowLabel({ region: 'N', orderId: 9 }, composite)).toBe('9');
        expect(getJoinedRowLabel({ id: 7, label: 'Spring order' }, { ...orders, labelColumn: 'status' })).toBe('Spring order');
    });

    it('drills into a key-labelled row with no label, so the breadcrumb keeps #key', () => {
        const onOpen = vi.fn();
        const def = getTableColumns(lines, schema, undefined, onOpen).find((c) => c.id === 'orderId')! as unknown as {
            cell: (ctx: { row: { original: Record<string, unknown>; index: number } }) => ReactNode;
        };
        const { getByRole } = render(<>{def.cell({ row: { original: { orderLineId: 3, orderId: 7, salesOrder: { id: 7 } }, index: 0 } })}</>);
        fireEvent.click(getByRole('button', { name: 'Open in side column' }));
        expect(onOpen).toHaveBeenCalledWith({ tableName: 'salesOrder', filterId: '7', filterLabel: undefined });
    });

    it('shows nothing for a non-key label the row does not carry', () => {
        expect(getJoinedRowLabel({ id: 7 }, { ...orders, labelColumn: 'status' })).toBe('');
        expect(getJoinedRowLabel(undefined, orders)).toBe('');
    });
});

describe('drill buttons carry the drilled row\'s label for the breadcrumb', () => {
    const col = (name: string, isPrimaryKey = false, paramType = 'Int'): Column => ({
        dbName: name, graphQlName: name, name, label: name, paramType, dbType: paramType === 'Int' ? 'int' : 'nvarchar',
        isPrimaryKey, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {},
    });
    const byCustomer = { name: 'customer', fieldName: 'customer', sourceColumnNames: ['customerId'], destinationTable: 'customer', destinationColumnNames: ['customerId'] } as unknown as Join;
    const toOrders = { name: 'salesOrder', fieldName: 'salesOrder', sourceColumnNames: ['customerId'], destinationTable: 'salesOrder', destinationColumnNames: ['customerId'] } as unknown as Join;
    const customers: Table = {
        dbName: 'customer', graphQlName: 'customer', name: 'customer', label: 'Customer', labelColumn: 'name',
        primaryKeys: ['customerId'], isEditable: true, metadata: {}, columns: [col('customerId', true), col('name', false, 'String')],
        multiJoins: [toOrders], singleJoins: [],
    };
    const orders: Table = {
        dbName: 'salesOrder', graphQlName: 'salesOrder', name: 'salesOrder', label: 'Sales Order', labelColumn: 'orderId',
        primaryKeys: ['orderId'], isEditable: true, metadata: {}, columns: [col('orderId', true), col('customerId')],
        multiJoins: [], singleJoins: [byCustomer],
    };
    const schema = { findTable: (name: string) => (name === 'customer' ? customers : name === 'salesOrder' ? orders : undefined) } as unknown as SchemaContextValue;
    type CellDef = { cell: (ctx: { row: { original: Record<string, unknown>; index: number } }) => ReactNode };

    it('an FK drill names the linked row by its label', () => {
        const onOpen = vi.fn();
        const def = getTableColumns(orders, schema, undefined, onOpen).find((c) => c.id === 'customerId')! as unknown as CellDef;
        const { getByRole } = render(<>{def.cell({ row: { original: { orderId: 1, customerId: 8, customer: { id: 8, label: 'Ashgrove School' } }, index: 0 } })}</>);
        fireEvent.click(getByRole('button', { name: 'Open in side column' }));
        expect(onOpen).toHaveBeenCalledWith(expect.objectContaining({ tableName: 'customer', filterId: '8', filterLabel: 'Ashgrove School' }));
    });

    it('a child-list drill names the parent row by its own label column', () => {
        const onOpen = vi.fn();
        const def = getTableColumns(customers, schema, undefined, onOpen).find((c) => c.id === 'join_salesOrder')! as unknown as CellDef;
        const row = { customerId: 8, name: 'Ashgrove School', salesOrder: { total: 2, data: [{ orderId: 1 }, { orderId: 4 }] } };
        const { getByRole } = render(<>{def.cell({ row: { original: row, index: 0 } })}</>);
        fireEvent.click(getByRole('button', { name: 'Open in side column' }));
        expect(onOpen).toHaveBeenCalledWith(expect.objectContaining({ tableName: 'salesOrder', filterTable: 'customer', filterId: '8', filterLabel: 'Ashgrove School' }));
    });
});

// R1-13: a self-referencing FK whose label already says "Parent" read
// "Parent Parent Category Id" in the grid and the detail panel.
describe('self-referencing FK headers', () => {
    const col = (name: string, label: string): Column => ({
        dbName: name, graphQlName: name, name, label, paramType: 'Int',
        dbType: 'int', isPrimaryKey: name === 'category_id', isIdentity: false,
        isNullable: name !== 'category_id', isReadOnly: false, metadata: {},
    });
    const table: Table = {
        dbName: 'categories', graphQlName: 'categories', name: 'categories', label: 'Categories', labelColumn: 'category_id',
        primaryKeys: ['category_id'], isEditable: true, metadata: {},
        columns: [col('category_id', 'Category Id'), col('parent_category_id', 'Parent Category Id'), col('owner_id', 'Owner Id')],
        singleJoins: [
            { name: 'parent', sourceColumnNames: ['parent_category_id'], destinationTable: 'categories', destinationColumnNames: ['category_id'] },
            { name: 'owner', sourceColumnNames: ['owner_id'], destinationTable: 'categories', destinationColumnNames: ['category_id'] },
        ],
        multiJoins: [],
    };
    const schema = { findTable: (name: string) => (name === 'categories' ? table : undefined), data: [table] } as unknown as SchemaContextValue;
    const headerTitle = (id: string) => {
        const def = getTableColumns(table, schema).find((c) => c.id === id)! as unknown as { header: (ctx: unknown) => { props: { title: string } } };
        return def.header({ column: {}, table: {} }).props.title;
    };

    it('says Parent once when the label already starts with it', () => {
        expect(headerTitle('parent_category_id')).toBe('Parent Category Id');
    });

    it('still marks a self-reference whose label does not say Parent', () => {
        expect(headerTitle('owner_id')).toBe('Parent Owner Id');
    });

    it('matches the role word, not a prefix of a longer word', () => {
        expect(relationHeaderLabel('Parent', 'Parental Rating')).toBe('Parent Parental Rating');
        expect(relationHeaderLabel('Child', 'child_nodes')).toBe('child_nodes');
        expect(relationHeaderLabel('Child', 'Categories')).toBe('Child Categories');
    });
});

describe('FK cell: a NULL key and a key with no linked row read differently (T-07)', () => {
    // catalog.ProductMedia row 9 holds ProductId 17, a product that no longer
    // exists. The grid selects `productId product { id label }`; the server
    // answers `product: null`, and the cell read NULL, hiding the orphan.
    const col = (name: string, isPrimaryKey = false, paramType = 'Int'): Column => ({
        dbName: name, graphQlName: name, name, label: name, paramType, dbType: 'int',
        isPrimaryKey, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {},
    });
    const products: Table = {
        dbName: 'Product', graphQlName: 'product', name: 'product', label: 'Product', labelColumn: 'name',
        primaryKeys: ['productId'], isEditable: true, metadata: {}, columns: [col('productId', true), col('name', false, 'String')],
        multiJoins: [], singleJoins: [],
    };
    const keyless: Table = {
        dbName: 'Legacy', graphQlName: 'legacy', name: 'legacy', label: 'Legacy', labelColumn: 'code',
        primaryKeys: [], isEditable: false, metadata: {}, columns: [col('code')], multiJoins: [], singleJoins: [],
    };
    // A declared constraint and a link inferred from the column name reach the
    // client as the same Join; both shapes are pinned (aliased and not).
    const declared = { name: 'product', fieldName: 'product', sourceColumnNames: ['productId'], destinationTable: 'product', destinationColumnNames: ['productId'] } as unknown as Join;
    const byConvention = { name: 'altProduct', fieldName: 'altProduct', sourceColumnNames: ['altProductId'], destinationTable: 'product', destinationColumnNames: ['productId'] } as unknown as Join;
    const toKeyless = { name: 'legacy', sourceColumnNames: ['code'], destinationTable: 'legacy', destinationColumnNames: [] } as unknown as Join;
    const media: Table = {
        dbName: 'ProductMedia', graphQlName: 'productMedia', name: 'productMedia', label: 'Product Media', labelColumn: 'mediaId',
        primaryKeys: ['mediaId'], isEditable: true, metadata: {},
        columns: [col('mediaId', true), col('productId'), col('altProductId'), col('code')],
        multiJoins: [], singleJoins: [declared, byConvention, toKeyless],
    };
    const schema = { findTable: (name: string) => (name === 'product' ? products : name === 'legacy' ? keyless : undefined) } as unknown as SchemaContextValue;
    const cell = (id: string, original: Record<string, unknown>) => {
        const def = getTableColumns(media, schema).find((c) => c.id === id)! as unknown as {
            cell: (ctx: { row: { original: Record<string, unknown>; index: number } }) => ReactNode;
        };
        return render(<>{def.cell({ row: { original, index: 0 } })}</>).container;
    };

    it.each([
        ['a declared foreign key', 'productId', 'product'],
        ['a link inferred from the column name', 'altProductId', 'altProduct'],
    ])('%s with no linked row shows the key, marked as matching nothing', (_kind, id, field) => {
        const container = cell(id, { mediaId: 9, [id]: 17, [field]: null });
        expect(container.textContent).not.toContain('NULL');
        const marked = container.querySelector('[data-unmatched-key]');
        expect(marked).not.toBeNull();
        expect(marked!.textContent).toContain('17');
        expect(marked!.getAttribute('title')).toBe('no matching Product row');
        // What a screen reader hears: the key and the marker; the badge's short word is hidden from it.
        expect(marked!.querySelector('.sr-only')!.textContent).toBe(' (no matching Product row)');
        expect(marked!.querySelector('[aria-hidden="true"]')!.textContent).toBe('no match');
    });

    // WordPress stores 0 for "no parent": every ordinary post read "0 no match" in red.
    it.each([0, '0'])('a key of %j with no linked row reads as no link, without the marker', (key) => {
        const container = cell('productId', { mediaId: 9, productId: key, product: null });
        expect(container.querySelector('[data-unmatched-key]')).toBeNull();
        expect(container.querySelector('[data-no-link]')!.textContent).toBe('0 (none)');
    });

    it('a linked row whose key is 0 still shows its label', () => {
        const container = cell('productId', { mediaId: 9, productId: 0, product: { productId: 0, name: 'Free sample' } });
        expect(container.querySelector('[data-no-link]')).toBeNull();
    });

    it('a NULL key still reads NULL, with no marker', () => {
        const container = cell('productId', { mediaId: 8, productId: null, product: null });
        expect(container.textContent).toBe('NULL');
        expect(container.querySelector('[data-unmatched-key]')).toBeNull();
    });

    it('control: a matched key shows its linked row, unmarked', () => {
        const container = cell('productId', { mediaId: 1, productId: 4, product: { id: 4, label: 'Trowel' } });
        expect(container.querySelector('a')?.textContent).toBe('Trowel');
        expect(container.querySelector('[data-unmatched-key]')).toBeNull();
    });

    it('a key whose target has no key columns (no link selected) shows the key, never NULL', () => {
        expect(cell('code', { mediaId: 1, code: 5 }).textContent).toBe('5');
    });
});
