import { describe, it, expect, vi } from 'vitest';
import { renderHook, render, waitFor } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import type { ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { FetcherProvider, type GraphQLFetcher } from '../common/fetcher';
import { isJsonNullCell, JSON_NULL_COLUMNS, useNullProbe } from './useNullProbe';
import { buildNullProbeQuery } from '../lib/query-builder';
import { getTableColumns } from './useDataTable';
import type { Column, SchemaContextValue, Table } from '../types/schema';

const col = (name: string, over: Partial<Column> = {}): Column => ({
    dbName: name, graphQlName: name, name, label: name, paramType: 'String', dbType: 'nvarchar(40)',
    isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {},
    ...over,
} as Column);

// dbo.Attachment: Content and Thumbnail are large binaries the grid does not select.
const attachment: Table = {
    dbName: 'Attachment', graphQlName: 'attachment', name: 'attachment', label: 'Attachment', labelColumn: 'fileName',
    primaryKeys: ['attachmentId'], isEditable: true, metadata: {}, multiJoins: [], singleJoins: [],
    columns: [
        col('attachmentId', { isPrimaryKey: true, paramType: 'Int!', dbType: 'int' }),
        col('fileName'),
        col('content', { dbType: 'varbinary(max)', isLargeValue: true }),
        col('meta', { paramType: 'JSON', dbType: 'jsonb' }),
    ],
} as Table;

function harness(answer: (query: string, variables: Record<string, unknown>) => unknown) {
    const query = vi.fn(async (q: string, v: Record<string, unknown>) => answer(q, v));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const wrapper = ({ children }: { children: ReactNode }) => (
        <QueryClientProvider client={client}>
            <FetcherProvider value={{ query } as unknown as GraphQLFetcher}>{children}</FetcherProvider>
        </QueryClientProvider>
    );
    return { query, wrapper };
}

describe('buildNullProbeQuery', () => {
    it("asks, per column, which of the page's rows hold SQL NULL, by every key column", () => {
        const enrollment = { name: 'enrollment', primaryKeys: ['course_code', 'year'], columns: [col('course_code'), col('year', { paramType: 'Int!' })] };
        const request = buildNullProbeQuery(enrollment, [{ course_code: 'BIO101', year: 2026 }], ['grade', 'doc'])!;
        expect(request.query).toBe(
            'query NullProbe_enrollment($pk0_course_code: String, $pk0_year: Int) { '
            + 'n0: enrollment(filter: {and: [{and: [{course_code: {_eq: $pk0_course_code}}, {year: {_eq: $pk0_year}}]}, {grade: {_null: true}}]} limit: 1) { data { course_code year } } '
            + 'n1: enrollment(filter: {and: [{and: [{course_code: {_eq: $pk0_course_code}}, {year: {_eq: $pk0_year}}]}, {doc: {_null: true}}]} limit: 1) { data { course_code year } } }',
        );
        expect(request.variables).toEqual({ pk0_course_code: 'BIO101', pk0_year: 2026 });
    });

    it('asks nothing of a keyless table or with no columns', () => {
        expect(buildNullProbeQuery({ name: 'staging', primaryKeys: [], columns: [] }, [{}], ['x'])).toBeNull();
        expect(buildNullProbeQuery(attachment, [{ attachmentId: 1 }], [])).toBeNull();
    });
});

describe('useNullProbe', () => {
    // Row 8 holds SQL NULL content, row 1 real bytes; meta is SQL NULL on row 1
    // and jsonb 'null' on row 8. The page read cannot tell either apart.
    const page = [
        { attachmentId: 1, fileName: 'invoice.pdf', meta: null },
        { attachmentId: 8, fileName: 'empty.bin', meta: null },
    ];

    it('marks a NULL deferred binary as null and a JSON null as JSON null', async () => {
        const { wrapper, query } = harness((q) => {
            expect(q).toContain('NullProbe_attachment');
            return { n0: { data: [{ attachmentId: 8 }] }, n1: { data: [{ attachmentId: 1 }] } };
        });
        const { result } = renderHook(() => useNullProbe(attachment, page), { wrapper });
        await waitFor(() => expect(result.current).not.toBe(page));
        const [one, eight] = result.current;
        expect(one).not.toHaveProperty('content');
        expect((eight as Record<string, unknown>).content).toBeNull();
        expect(isJsonNullCell(one, 'meta')).toBe(false);
        expect(isJsonNullCell(eight, 'meta')).toBe(true);
        // The marker is invisible to copy and export.
        expect(Object.keys(eight)).not.toContain(String(JSON_NULL_COLUMNS));
        expect(JSON.stringify(eight)).toBe('{"attachmentId":8,"fileName":"empty.bin","meta":null,"content":null}');
        expect(query).toHaveBeenCalledTimes(1);
    });

    it('sends no probe for a page with nothing to ask', () => {
        const plain = { ...attachment, columns: attachment.columns.filter((c) => c.name !== 'content') } as Table;
        const { wrapper, query } = harness(() => ({}));
        const rows = [{ attachmentId: 1, fileName: 'a', meta: { a: 1 } }];
        const { result } = renderHook(() => useNullProbe(plain, rows), { wrapper });
        expect(result.current).toBe(rows);
        expect(query).not.toHaveBeenCalled();
    });
});

// H-37 / H-34: what the cells then say.
describe('content cells after the null probe', () => {
    const schema = { findTable: () => undefined } as unknown as SchemaContextValue;
    const cell = (id: string, original: Record<string, unknown>) => {
        const def = getTableColumns(attachment, schema).find((c) => c.id === id)! as unknown as {
            cell: (ctx: { row: { original: Record<string, unknown>; index: number } }) => ReactNode;
        };
        return render(<>{def.cell({ row: { original, index: 0 } })}</>).container;
    };

    it('a NULL binary says NULL; one not fetched keeps its content badge', () => {
        expect(cell('content', { attachmentId: 8, content: null }).textContent).toBe('NULL');
        expect(cell('content', { attachmentId: 1 }).textContent).toContain('content');
    });

    it('a JSON null says null, and a SQL NULL says NULL', () => {
        const jsonNull = { attachmentId: 8, meta: null, [JSON_NULL_COLUMNS]: new Set(['meta']) };
        expect(cell('meta', jsonNull).textContent).toBe('null');
        expect(cell('meta', { attachmentId: 1, meta: null }).textContent).toBe('NULL');
    });

    // H-38: the sort arrow on Content did nothing and cleared the sort.
    it('offers no sort on a large binary or JSON column, and keeps it on the rest', () => {
        const byId = new Map(getTableColumns(attachment, schema).map((c) => [c.id, c]));
        expect(byId.get('content')!.enableSorting).toBe(false);
        expect(byId.get('meta')!.enableSorting).toBe(false);
        expect(byId.get('fileName')!.enableSorting).not.toBe(false);
    });
});
