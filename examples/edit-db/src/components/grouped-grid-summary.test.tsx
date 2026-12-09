import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { describe, expect, it, vi } from 'vitest';
import { FetcherProvider, type GraphQLFetcher } from '@/common/fetcher';
import { GroupedGridSummary } from './grouped-grid-summary';
import type { GroupingRow } from '@/lib/grid-grouping';

function renderSummary(fetcher: GraphQLFetcher, rows: GroupingRow[] = [{ value: null, count: 2, sum: undefined }], pageSize = 20) {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    return render(
        <QueryClientProvider client={client}>
            <FetcherProvider value={fetcher}>
                <GroupedGridSummary
                    label="Status"
                    rows={rows}
                    pageSize={pageSize}
                    sort={{ field: 'key', desc: false }}
                    onSortChange={() => { /* test default */ }}
                    memberRequest={(value) => ({
                        query: 'query Members { orders { total data { status } } }',
                        variables: { filter: { status: value === null ? { _null: true } : { _eq: value } } },
                        responseKey: 'orders',
                    })}
                />
            </FetcherProvider>
        </QueryClientProvider>,
    );
}

describe('GroupedGridSummary', () => {
    it('expands a null aggregate bucket through its server-only member request', async () => {
        const query = vi.fn(async () => ({ orders: { total: 2, data: [{ status: null }] } }));
        renderSummary({ query: query as GraphQLFetcher['query'] });

        fireEvent.click(screen.getByRole('button', { name: '(null)' }));

        await waitFor(() => expect(query).toHaveBeenCalledWith(
            expect.any(String),
            { filter: { status: { _null: true } } },
            expect.objectContaining({ signal: expect.any(AbortSignal) }),
        ));
        expect(await screen.findByText('2 matching members')).toBeInTheDocument();
        expect(screen.getByText(/"status": null/)).toBeInTheDocument();
    });

    // T-02's sibling: a bucket of a foreign key read as the customer's id.
    it("names a labelled bucket by its linked row's label, keeps the key on it, and expands by the key", async () => {
        const query = vi.fn(async () => ({ orders: { total: 1, data: [{ status: 7 }] } }));
        renderSummary({ query: query as GraphQLFetcher['query'] }, [{ value: 7, label: 'Ada Lovelace', count: 1, sum: undefined }]);

        const bucket = screen.getByRole('button', { name: 'Ada Lovelace' });
        expect(bucket).toHaveAttribute('title', '#7');
        expect(screen.queryByRole('button', { name: '7' })).toBeNull();
        fireEvent.click(bucket);
        await waitFor(() => expect(query).toHaveBeenCalledWith(expect.any(String), { filter: { status: { _eq: 7 } } }, expect.anything()));
    });

    it('pages aggregate headers by the active grid page size rather than a hard-coded group limit', () => {
        const rows = Array.from({ length: 11 }, (_, index) => ({ value: `status-${index}`, count: 1, sum: undefined }));
        renderSummary({ query: vi.fn() }, rows, 10);

        expect(screen.getByText('status-0')).toBeInTheDocument();
        expect(screen.queryByText('status-10')).not.toBeInTheDocument();
        fireEvent.click(screen.getByRole('button', { name: 'Next groups' }));
        expect(screen.getByText('status-10')).toBeInTheDocument();
        expect(screen.getByText('Group page 2 of 2')).toBeInTheDocument();
    });

    it('says when the server had more groups than were fetched', () => {
        const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
        const rows = [{ value: 'a', count: 1, sum: undefined }];
        const view = (truncated: boolean) => <QueryClientProvider client={client}><FetcherProvider value={{ query: vi.fn() }}>
            <GroupedGridSummary label="Status" rows={rows} truncated={truncated} pageSize={20} sort={{ field: 'key', desc: false }} onSortChange={() => { /* unused */ }} memberRequest={() => ({ query: '', variables: {}, responseKey: 'orders' })} />
        </FetcherProvider></QueryClientProvider>;
        const { rerender } = render(view(false));
        expect(screen.getByText('1 groups')).toBeInTheDocument();
        expect(screen.queryByText(/More than \d+ groups match/)).not.toBeInTheDocument();
        rerender(view(true));
        expect(screen.getByText('First 1 groups')).toBeInTheDocument();
        // The count is the window the server returned, not a client constant:
        // under a lower max-query-rows the cut lands below GROUPING_BUCKET_CAP.
        expect(screen.getByRole('note')).toHaveTextContent(/More than 1 groups match\. Only the first 1 by Status/);
    });

    it('defines explicit aggregate key/count ordering controls', () => {
        const onSortChange = vi.fn();
        const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
        render(<QueryClientProvider client={client}><FetcherProvider value={{ query: vi.fn() }}>
            <GroupedGridSummary label="Status" rows={[]} pageSize={20} sort={{ field: 'key', desc: false }} onSortChange={onSortChange} memberRequest={() => ({ query: '', variables: {}, responseKey: 'orders' })} />
        </FetcherProvider></QueryClientProvider>);

        fireEvent.change(screen.getByLabelText('Group order'), { target: { value: 'count:desc' } });
        expect(onSortChange).toHaveBeenCalledWith({ field: 'count', desc: true });
    });

    it('shows a total over a money column as the column cells read it', () => {
        // A sum arrives as a JSON number; over money it read "2,755.8" beside "575.00" cells.
        const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
        const twoDecimals = new Intl.NumberFormat(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 4 }).format(2755.8);
        render(
            <QueryClientProvider client={client}>
                <FetcherProvider value={{ query: vi.fn() }}>
                    <GroupedGridSummary
                        label="Status"
                        rows={[{ value: 'paid', count: 3, sum: 2755.8 }]}
                        sumLabel="Total"
                        sumColumn={{ dbType: 'money', scale: null }}
                        pageSize={20}
                        sort={{ field: 'key', desc: false }}
                        onSortChange={() => { /* test default */ }}
                        memberRequest={() => ({ query: '', variables: {}, responseKey: 'orders' })}
                    />
                </FetcherProvider>
            </QueryClientProvider>,
        );

        expect(screen.getByText(twoDecimals)).toBeInTheDocument();
    });
});
