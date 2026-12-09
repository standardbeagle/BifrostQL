import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { formatCellForDisplay, formatMeasureForDisplay } from '@bifrostql/react';
import { useFetcher } from '@/common/fetcher';
import { useEditorQueryKey } from '@/lib/query-keys';
import type { GridGroupMemberRequest, GroupingRow, GroupingSort } from '@/lib/grid-grouping';

interface GroupedGridSummaryProps {
    label: string;
    rows: readonly GroupingRow[];
    /** The server had more buckets than it returned (the cap or its row ceiling); `rows` is the first window in key order. */
    truncated?: boolean;
    loading?: boolean;
    error?: Error | null;
    sumLabel?: string;
    /** The summed column, so a total over money reads as its cells do (`2,755.80`). */
    sumColumn?: { dbType?: string | null; scale?: number | null } | null;
    /** Uses the active grid page-size preference, not an unrelated constant. */
    pageSize: number;
    /** Aggregate bucket order; member rows retain the active flat-grid order. */
    sort: GroupingSort;
    onSortChange: (sort: GroupingSort) => void;
    memberRequest: (value: unknown) => GridGroupMemberRequest;
}

/** Server aggregate groups with local group paging and one expandable, server-filtered member bucket. */
export function GroupedGridSummary({ label, rows, truncated, loading, error, sumLabel, sumColumn, pageSize, sort, onSortChange, memberRequest }: GroupedGridSummaryProps) {
    const fetcher = useFetcher();
    const editorKey = useEditorQueryKey();
    const [page, setPage] = useState(0);
    const [expanded, setExpanded] = useState<GroupingRow | null>(null);
    const groupIdentity = rows.map((row) => `${String(row.value)}:${row.count}:${String(row.sum)}`).join('|');
    // Aggregate keys and result sets change together on table/filter navigation.
    // Do not leave an old member bucket expanded beneath the new aggregate list.
    // Reset while rendering, before the member request is derived, so the old
    // bucket is never queried or painted against the new groups.
    const [groupScope, setGroupScope] = useState({ label, groupIdentity, pageSize });
    if (groupScope.label !== label || groupScope.groupIdentity !== groupIdentity || groupScope.pageSize !== pageSize) {
        setGroupScope({ label, groupIdentity, pageSize });
        setPage(0);
        setExpanded(null);
    }
    const request = expanded === null ? null : memberRequest(expanded.value);
    const members = useQuery({
        queryKey: editorKey('groupMembers', request?.query, request?.variables),
        queryFn: ({ signal }) => fetcher.query<Record<string, { total?: number; data?: Record<string, unknown>[] }>>(request!.query, request!.variables, { signal }),
        enabled: request !== null,
    });
    if (error) return <p role="alert" className="px-2 py-1 text-sm text-destructive">Grouping failed: {error.message}</p>;
    if (loading) return <p className="px-2 py-1 text-sm text-muted-foreground">Loading grouped results…</p>;
    // Group pages intentionally follow the active grid page-size preference so
    // switching 10/20/50 rows per page has the same meaning in either mode.
    const safePageSize = Math.max(1, pageSize);
    const pageCount = Math.max(1, Math.ceil(rows.length / safePageSize));
    const visible = rows.slice(Math.min(page, pageCount - 1) * safePageSize, (Math.min(page, pageCount - 1) + 1) * safePageSize);
    const memberPage = request ? members.data?.[request.responseKey] : undefined;
    return <div className="border-b px-2 py-2" role="group" aria-label={`Grouped by ${label}`}>
        <div className="mb-1 flex items-center justify-between gap-2 text-sm font-medium">
            <span>Grouped by {label}</span>
            <label className="text-xs font-normal text-muted-foreground">Group order
                <select
                    aria-label="Group order"
                    className="ml-1 rounded border bg-background px-1 py-0.5 text-foreground"
                    value={`${sort.field}:${sort.desc ? 'desc' : 'asc'}`}
                    onChange={(event) => {
                        const [field, direction] = event.target.value.split(':');
                        onSortChange({ field: field === 'count' ? 'count' : 'key', desc: direction === 'desc' });
                    }}
                >
                    <option value="key:asc">{label} ascending</option>
                    <option value="key:desc">{label} descending</option>
                    <option value="count:desc">Count high to low</option>
                    <option value="count:asc">Count low to high</option>
                </select>
            </label>
            <span className="text-muted-foreground">{truncated ? `First ${rows.length} groups` : `${rows.length} groups`}</span>
        </div>
        {truncated && <p role="note" className="mb-1 text-xs text-muted-foreground">More than {rows.length} groups match. Only the first {rows.length} by {label} are shown and ordered; narrow the filter to see the rest.</p>}
        <div className="grid grid-cols-[minmax(0,1fr)_auto_auto] gap-x-4 gap-y-1 text-sm">
            {visible.map((row, index) => <div key={`${String(row.value)}-${index}`} className="contents">
                <button type="button" className="text-left underline-offset-2 hover:underline" aria-expanded={expanded === row} title={row.label !== undefined ? `#${String(row.value)}` : undefined} onClick={() => setExpanded(expanded === row ? null : row)}>{row.label ?? (row.value === null || row.value === undefined ? '(null)' : formatCellForDisplay(row.value))}</button>
                <span className="tabular-nums text-muted-foreground">{row.count}</span>
                <span className="tabular-nums text-muted-foreground">{sumLabel ? (formatMeasureForDisplay(row.sum, sumColumn) ?? String(row.sum ?? '—')) : ''}</span>
            </div>)}
            {rows.length === 0 && <span className="text-muted-foreground">No grouped results.</span>}
        </div>
        {rows.length > safePageSize && <div className="mt-2 flex items-center gap-2 text-xs"><button type="button" disabled={page === 0} onClick={() => setPage((current) => current - 1)}>Previous groups</button><span>Group page {Math.min(page, pageCount - 1) + 1} of {pageCount}</span><button type="button" disabled={page >= pageCount - 1} onClick={() => setPage((current) => current + 1)}>Next groups</button></div>}
        {request && <div className="mt-2 rounded bg-muted/40 p-2 text-xs" aria-live="polite">
            {members.isLoading ? 'Loading group members…' : members.error ? 'Group member query failed.' : <><div>{memberPage?.total ?? 0} matching members</div><pre className="max-h-32 overflow-auto">{JSON.stringify(memberPage?.data ?? [], null, 2)}</pre></>}
        </div>}
    </div>;
}
