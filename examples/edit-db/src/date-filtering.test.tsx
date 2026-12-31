import { describe, it, expect, vi, beforeEach, afterEach, afterAll } from 'vitest';
import { render, screen, fireEvent, waitFor, cleanup } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';

// A zone west of UTC, pinned before the formatters build their Intl objects at
// import: there a date read as UTC midnight shows as the day before.
const savedTz = vi.hoisted(() => {
    const saved = process.env.TZ;
    process.env.TZ = 'America/Los_Angeles';
    return saved;
});

import { DB_SCHEMA_QUERY } from '@bifrostql/react';
import { Editor } from './editor';
import type { GraphQLFetcher } from './common/fetcher';
import { serializeColumnFilters, type ColumnFilterValue } from './lib/query-builder';

afterAll(() => {
    if (savedTz === undefined) delete process.env.TZ; else process.env.TZ = savedTz;
});

const column = (name: string, paramType: string, dbType: string, isPrimaryKey = false) => ({
    dbName: name, graphQlName: name, paramType, dbType, isPrimaryKey, isIdentity: false, isNullable: false,
    isReadOnly: false, isLargeValue: false, readable: true, writable: true, required: true, inputType: null, metadata: [],
});

const schemaWith = (paramType: string, dbType: string) => ({
    _maxQueryRows: 5000,
    _dbSchema: [{
        schema: 'dbo', dbName: 'orders', graphQlName: 'orders', labelColumn: 'id', primaryKeys: ['id'], isEditable: true,
        allowedActions: ['read'], metadata: [], columns: [column('id', 'Int!', 'int', true), column('ordered_at', paramType, dbType)],
        singleJoins: [], multiJoins: [], manyToManyJoins: [], indexes: [],
    }],
});

function open(paramType: string, dbType: string, filter: ColumnFilterValue) {
    const reads: Array<{ query: string; variables?: Record<string, unknown> }> = [];
    const fetcher = {
        query: vi.fn(async (query: string, variables?: Record<string, unknown>) => {
            if (query === DB_SCHEMA_QUERY) return schemaWith(paramType, dbType);
            reads.push({ query, variables });
            return { orders: { data: [{ id: 1, ordered_at: '2026-12-01' }], total: 1, offset: 0, limit: 50 } };
        }),
    } as unknown as GraphQLFetcher;
    const cf = serializeColumnFilters([{ id: 'ordered_at', value: filter }]);
    render(<Editor fetcher={fetcher} uiPath={`/orders?cf=${encodeURIComponent(cf)}`} />);
    return reads;
}

const chipText = () => waitFor(() => {
    const remove = document.querySelector('[data-chip-remove]');
    if (!remove?.parentElement) throw new Error('no chip yet');
    return remove.parentElement;
});

class NoopResizeObserver {
    observe() {}
    unobserve() {}
    disconnect() {}
}

beforeEach(() => {
    Element.prototype.hasPointerCapture ??= () => false;
    Element.prototype.scrollIntoView ??= () => undefined;
    vi.stubGlobal('ResizeObserver', NoopResizeObserver);
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

// What each engine reports for a date or date-time column.
const dateTypes: Array<[string, string, string]> = [
    ['SQL Server and PostgreSQL date', 'String!', 'date'],
    ['SQLite date', 'String', 'DATE'],
    ['MySQL date', 'String', 'date'],
    ['PostgreSQL timestamp', 'String!', 'timestamp without time zone'],
    ['PostgreSQL timestamptz', 'String!', 'timestamp with time zone'],
    ['SQL Server datetime2', 'DateTime!', 'datetime2'],
    ['SQL Server smalldatetime', 'DateTime', 'smalldatetime'],
    ['SQL Server datetimeoffset', 'DateTimeOffset', 'datetimeoffset'],
    ['MySQL timestamp', 'DateTime', 'timestamp'],
];

describe('filtering a date column', () => {
    it.each(dateTypes)('%s has date operators and a date picker', async (_engine, paramType, dbType) => {
        open(paramType, dbType, { operator: '_gte', value: '2026-12-01' });
        const chip = await chipText();
        expect(chip).toHaveTextContent('on or after Dec 1, 2026');

        fireEvent.click(chip.querySelector<HTMLButtonElement>('button:not([data-chip-remove])')!);

        expect(await screen.findByLabelText('Filter date')).toHaveValue('2026-12-01');
    });

    it('shows a partly typed text filter as typed, not as a shifted day', async () => {
        open('String!', 'date', { operator: '_contains', value: '2026-12' });
        const chip = await chipText();
        expect(chip).toHaveTextContent('contains 2026-12');
        expect(chip).not.toHaveTextContent('Nov');
    });

    it('sends a range on a date column as the two days', async () => {
        const reads = open('String!', 'date', { operator: '_between', value: ['2026-12-01', '2026-12-31'] });
        await waitFor(() => expect(reads.length).toBeGreaterThan(0));
        expect(reads[0].variables?.filter).toEqual({ ordered_at: { _gte: '2026-12-01', _lte: '2026-12-31' } });
    });

    it('covers the whole day on a PostgreSQL timestamp', async () => {
        const reads = open('String!', 'timestamp without time zone', { operator: '_eq', value: '2026-12-01' });
        await waitFor(() => expect(reads.length).toBeGreaterThan(0));
        expect(reads[0].variables?.filter).toEqual({ ordered_at: { _gte: '2026-12-01T00:00:00.000', _lte: '2026-12-01T23:59:59.999' } });
    });

    it('names the local zone on a PostgreSQL timestamptz', async () => {
        const reads = open('String!', 'timestamp with time zone', { operator: '_lt', value: '2026-12-01' });
        await waitFor(() => expect(reads.length).toBeGreaterThan(0));
        expect(reads[0].variables?.filter).toEqual({ ordered_at: { _lt: '2026-12-01T00:00:00.000-08:00' } });
    });
});
