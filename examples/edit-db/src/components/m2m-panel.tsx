import { useState, useCallback, useEffect, useMemo, useRef } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Link2, Plus, Unlink, Search, Loader2 } from 'lucide-react';
import type { ManyToManyJoin, Table } from '../types/schema';
import type { DrillFrame } from '../lib/drill-stack';
import { useSchema } from '../hooks/useSchema';
import { useFetcher } from '../common/fetcher';
import { useEditorQueryKey } from '../lib/query-keys';
import { useTableMutation } from '../hooks/useTableMutation';
import { useDeleteMutation } from '../hooks/useDeleteMutation';
import { tableWriteAccess } from '../lib/table-access';
import { useToast } from '../hooks/useToast';
import { m2mRowsQuery, payloadColumns, targetDisplay, attachJunctionDetail, m2mTargetPickerPlan, m2mTargetIdentityColumns, type M2mTargetPickerPlan } from '../lib/m2m';
import { pkFilterFor, encodeRouteParts } from '../lib/row-id';
import { hasOwnLabel } from '../lib/row-label';
import { matchesLabel } from '../lib/label-match';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Dialog, DialogContent, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { ConfirmDialog } from '@/components/confirm-dialog';
import { Link } from '../hooks/usePath';
import { formatColumnValue } from '../lib/format-value';

const M2M_ROW_LIMIT = 200;
// Server-side search narrows on the server, so a small window suffices; the
// client-filter fallback (non-String label) needs a larger window to stay usable.
const M2M_PICKER_SERVER_LIMIT = 50;
const M2M_PICKER_CLIENT_LIMIT = 500;

interface M2mPanelProps {
    m2m: ManyToManyJoin;
    parentRowId: string;
    onOpenColumn?: (panel: DrillFrame) => void;
}

type JunctionRow = Record<string, unknown>;

/**
 * One detail tab for a many-to-many relationship. The junction is skipped for
 * navigation: each row shows the linked target entity (resolved through the
 * junction) alongside the junction payload columns. Links can be attached
 * (insert a junction row) and detached (delete the junction row by its primary
 * key).
 */
export function M2mPanel({ m2m, parentRowId, onOpenColumn }: M2mPanelProps) {
    const schema = useSchema();
    const junction = schema.findTable(m2m.junctionTable);
    const target = schema.findTable(m2m.targetTable);

    // Resolve the relationship's tables BEFORE mounting anything that builds a
    // mutation from them. The body used to run with `useDeleteMutation(junction ??
    // parentTable)` — a delete bound to the PARENT table, held off from firing
    // only by an `if (!junction) return;` inside the handler. A delete aimed at
    // the wrong table must not be constructible at all, so the guard lives here,
    // above the hook, and the body takes both tables as non-null.
    if (!junction || !target) {
        return <div className="p-4 text-sm text-muted-foreground">Relationship schema unavailable.</div>;
    }
    return (
        <M2mPanelBody
            m2m={m2m}
            parentRowId={parentRowId}
            onOpenColumn={onOpenColumn}
            junction={junction}
            target={target}
        />
    );
}

interface M2mPanelBodyProps extends M2mPanelProps {
    junction: Table;
    target: Table;
}

function M2mPanelBody({ m2m, parentRowId, onOpenColumn, junction, target }: M2mPanelBodyProps) {
    const fetcher = useFetcher();
    const editorKey = useEditorQueryKey();
    const queryClient = useQueryClient();
    const { toast } = useToast();
    const [picking, setPicking] = useState(false);
    const [detachRow, setDetachRow] = useState<JunctionRow | null>(null);

    const detach = useDeleteMutation(junction);

    // Plan building fails fast on schema drift (junction/label column missing
    // from the schema). Contain the throw here so one broken relationship
    // degrades this panel alone instead of unwinding to the section-level
    // error boundary and taking the whole data surface with it.
    let rowsPlan = { query: null as string | null, variables: {} as Record<string, unknown> };
    let planError: Error | null = null;
    try {
        rowsPlan = m2mRowsQuery(junction, target, m2m, parentRowId);
    } catch (e) {
        planError = e as Error;
    }
    const { query, variables } = rowsPlan;

    // Memoize so the array identity is stable across renders — otherwise the
    // invalidate callback below (which depends on it) is rebuilt every render,
    // defeating its useCallback memoization.
    // The plan is rebuilt every render; key the variables by value so their
    // identity (and the key's) holds while the request is the same.
    const variablesJson = JSON.stringify(variables);
    const rowsVariables = useMemo(
        () => ({ ...(JSON.parse(variablesJson) as Record<string, unknown>), limit: M2M_ROW_LIMIT, offset: 0 }),
        [variablesJson],
    );
    const queryKey = useMemo(() => editorKey('m2mRows', query, rowsVariables), [editorKey, query, rowsVariables]);
    const { data, isLoading, error } = useQuery({
        queryKey,
        queryFn: () => fetcher.query<Record<string, { data: JunctionRow[] }>>(query!, rowsVariables),
        enabled: !!query,
    });

    const invalidate = useCallback(() => queryClient.invalidateQueries({ queryKey }), [queryClient, queryKey]);

    const handleDetach = useCallback(async (junctionRow: JunctionRow) => {
        const pk = pkFilterFor(junctionRow, junction);
        // Returning here RESOLVED, so the confirm dialog's `finally` closed and the
        // user was left believing the link had been removed while nothing was
        // deleted. Throw so the caller's catch reports it.
        if (!pk) {
            throw new Error(
                `This link cannot be removed: its ${junction.label} row is missing one or more key columns (${(junction.primaryKeys ?? []).join(', ') || 'none declared'}).`,
            );
        }
        await detach.deleteRow(pk);
        await invalidate();
    }, [junction, detach, invalidate]);

    if (planError) {
        return <div role="alert" className="p-4 text-sm text-destructive">Relationship misconfigured: {planError.message}</div>;
    }

    const rows = data?.[junction.name]?.data ?? [];
    const payload = payloadColumns(junction, m2m);
    // Linking inserts a junction row and detaching deletes one: each is gated by
    // what the caller's login may write on the junction table.
    const access = tableWriteAccess(junction);

    // Raw target-key values already linked to this parent, so the picker can
    // refuse a duplicate: re-linking would silently insert a duplicate junction
    // row (surrogate-PK junction) or fail with a raw PK-violation (composite
    // (src,tgt) PK junction). Keys compare as raw strings — the same form the
    // picker reads from its target rows. Bounded by M2M_ROW_LIMIT: links beyond
    // the fetched window can't be detected, which at worst re-allows the
    // pre-guard behavior for extreme link counts.
    // Both sides of the duplicate check derive their key from the SAME helper, so
    // they cannot drift. Keying on the first PK column alone collapsed two distinct
    // composite-PK rows that share it — one was wrongly marked "Already linked" and
    // its button disabled, making a real target unpickable.
    const identityColumns = m2mTargetIdentityColumns(target, m2m);
    const linkedTargetIds = new Set<string>();
    for (const row of rows) {
        const nested = row[m2m.junctionTargetField] as Record<string, unknown> | undefined;
        if (!nested) continue;
        if (identityColumns.some((c) => nested[c] == null)) continue;
        linkedTargetIds.add(encodeRouteParts(identityColumns.map((c) => nested[c])));
    }

    return (
        <div className="flex flex-col min-h-0 flex-1 overflow-hidden">
            <div className="flex items-center gap-2 px-2 py-1 bg-muted/20 border-b border-border shrink-0">
                <span className="inline-flex items-center gap-1 rounded-full border border-border bg-muted/40 px-2 py-0.5 text-xs text-muted-foreground" title={`Linked through ${junction.label}`}>
                    <Link2 className="size-3" />
                    via {junction.label}
                </span>
                {access.canCreate && (
                    <Button variant="ghost" size="sm" className="h-7 px-2 text-xs ml-auto" onClick={() => setPicking(true)}>
                        <Plus className="size-3 mr-1" /> Add link
                    </Button>
                )}
            </div>

            <div className="flex-1 min-h-0 overflow-auto">
                {error && <div role="alert" className="p-3 text-sm text-destructive">Error: {(error as Error).message}</div>}
                {isLoading && (
                    <div className="flex items-center gap-2 p-3 text-sm text-muted-foreground">
                        <Loader2 className="size-4 animate-spin" /> Loading…
                    </div>
                )}
                {!isLoading && rows.length === 0 && (
                    <div className="p-3 text-sm text-muted-foreground">No linked {target.label}.</div>
                )}
                {rows.length > 0 && (
                    <table className="w-full text-sm">
                        <thead>
                            <tr className="border-b border-border text-left text-xs text-muted-foreground">
                                <th className="px-2 py-1 font-medium">{target.label}</th>
                                {payload.map((c) => (
                                    <th key={c.name} className="px-2 py-1 font-medium">{c.label}</th>
                                ))}
                                {access.canDelete && <th className="px-2 py-1 w-8" aria-label="actions" />}
                            </tr>
                        </thead>
                        <tbody>
                            {rows.map((row, i) => {
                                const display = targetDisplay(row, m2m, target);
                                return (
                                    <tr key={i} className="border-b border-border/50 hover:bg-muted/30">
                                        <td className="px-2 py-1">
                                            {display ? (
                                                <span className="inline-flex items-center gap-1">
                                                    <Link to={`/${target.name}/${display.id}`} className="text-primary hover:underline">
                                                        {display.label}
                                                    </Link>
                                                    {onOpenColumn && (
                                                        <Button
                                                            variant="ghost"
                                                            size="icon-sm"
                                                            className="size-5"
                                                            onClick={() => onOpenColumn({ tableName: target.name, filterId: display.id, filterLabel: hasOwnLabel(target) ? display.label : undefined })}
                                                            aria-label={`Open ${display.label} in side column`}
                                                            title="Open in side column"
                                                        >
                                                            <Search className="size-3" />
                                                        </Button>
                                                    )}
                                                </span>
                                            ) : (
                                                <span className="text-muted-foreground">—</span>
                                            )}
                                        </td>
                                        {payload.map((c) => (
                                            <td key={c.name} className="px-2 py-1">{formatColumnValue(row[c.name], c)}</td>
                                        ))}
                                        {access.canDelete && (
                                            <td className="px-2 py-1">
                                                <Button
                                                    variant="ghost"
                                                    size="icon-sm"
                                                    className="size-6 text-muted-foreground hover:text-destructive"
                                                    onClick={() => setDetachRow(row)}
                                                    disabled={detach.isPending}
                                                    aria-label={`Detach ${display?.label ?? 'link'}`}
                                                    title="Detach"
                                                >
                                                    <Unlink className="size-3.5" />
                                                </Button>
                                            </td>
                                        )}
                                    </tr>
                                );
                            })}
                        </tbody>
                    </table>
                )}
                {rows.length >= M2M_ROW_LIMIT && (
                    <div className="px-3 py-2 text-xs text-muted-foreground italic border-t border-border">
                        Showing the first {M2M_ROW_LIMIT} links. Detach some or narrow the parent selection to see more.
                    </div>
                )}
            </div>

            {picking && (
                <TargetPicker
                    target={target}
                    junction={junction}
                    m2m={m2m}
                    parentRowId={parentRowId}
                    linkedIds={linkedTargetIds}
                    onClose={() => setPicking(false)}
                    onLinked={invalidate}
                />
            )}
            <ConfirmDialog
                open={detachRow !== null}
                onOpenChange={(open) => { if (!open) setDetachRow(null); }}
                title="Detach this link?"
                description={<p>This removes the link row. The {target.label} record itself is not deleted.</p>}
                confirmLabel="Detach"
                variant="destructive"
                isPending={detach.isPending}
                onConfirm={async () => {
                    try {
                        if (detachRow) await handleDetach(detachRow);
                    } catch (e) {
                        toast(`Detach failed: ${(e as Error).message}`, 'error');
                    } finally {
                        setDetachRow(null);
                    }
                }}
            />
        </div>
    );
}

interface TargetPickerProps {
    target: Table;
    junction: Table;
    m2m: ManyToManyJoin;
    parentRowId: string;
    /** Raw target-key values already linked to the parent — disabled in the list. */
    linkedIds: ReadonlySet<string>;
    onClose: () => void;
    onLinked: () => Promise<void> | void;
}

/** Dialog that lists target rows and inserts a junction row for the chosen one. */
function TargetPicker({ target, junction, m2m, parentRowId, linkedIds, onClose, onLinked }: TargetPickerProps) {
    const fetcher = useFetcher();
    const editorKey = useEditorQueryKey();
    // The two bridge FK columns are the only fields we insert; pass them as the
    // mutation's edit columns so their string route ids get numeric coercion.
    const fkColumns = junction.columns
        .filter((c) => m2m.junctionSourceColumnNames.includes(c.name) || m2m.junctionTargetColumnNames.includes(c.name))
        .map((column) => ({ column }));
    const attach = useTableMutation(junction, fkColumns, []);
    const [search, setSearch] = useState('');
    const [debounced, setDebounced] = useState('');

    // Debounce so each keystroke doesn't fire a query; the search runs
    // server-side so matches beyond the fetch limit stay findable.
    useEffect(() => {
        const t = setTimeout(() => setDebounced(search), 300);
        return () => clearTimeout(t);
    }, [search]);

    const term = debounced.trim();
    // Contained like M2mPanel's rows plan: a schema-drift throw degrades the
    // picker to an inline error instead of hitting the section error boundary.
    let pickerPlan: M2mTargetPickerPlan | null = null;
    let planError: Error | null = null;
    try {
        pickerPlan = m2mTargetPickerPlan(target, m2m, term);
    } catch (e) {
        planError = e as Error;
    }
    const { query, identityColumns, linkColumn, serverSearch } =
        pickerPlan ?? { query: '', identityColumns: [] as string[], linkColumn: '', serverSearch: false };
    const pickerLimit = serverSearch ? M2M_PICKER_SERVER_LIMIT : M2M_PICKER_CLIENT_LIMIT;

    const { data, isLoading } = useQuery({
        // Only vary the query by term when the server actually filters; otherwise
        // one fetch is reused and filtering happens client-side. The query text
        // is in the key: two relationships to one target can select different
        // link columns, and must not share rows that lack theirs.
        queryKey: editorKey('m2mTargets', query, serverSearch && term ? { limit: pickerLimit, search: term } : { limit: pickerLimit }),
        queryFn: ({ signal }) => fetcher.query<Record<string, { data: Record<string, unknown>[] }>>(
            query,
            serverSearch && term ? { limit: pickerLimit, search: term } : { limit: pickerLimit },
            { signal },
        ),
        enabled: pickerPlan !== null,
    });

    const allRows = data?.[target.name]?.data ?? [];
    const rows = serverSearch || !term
        ? allRows
        : allRows.filter((r) => matchesLabel(r, 'label', term));
    // Truncation is about the fetched window (allRows), not the client-filtered view.
    const windowFull = allRows.length >= pickerLimit;

    // attachJunctionDetail throws SYNCHRONOUSLY for a composite junction FK. That
    // throw used to land in the catch below, which exists for a REJECTED INSERT and
    // relies on attach.error to display the reason — but a plan failure never
    // reaches the mutation, so attach.error stayed null and clicking a target was a
    // permanent, entirely silent no-op. Build the payload OUTSIDE that catch and
    // keep its error in its own state, mirroring the picker's planError handling.
    const [attachPlanError, setAttachPlanError] = useState<Error | null>(null);

    // Synchronous in-flight guard: attach.isPending disables the rows only
    // after a re-render, so two clicks in one frame both reached insert.
    const pickInFlight = useRef(false);

    const handlePick = useCallback(async (rowKey: string, linkValue: string) => {
        // Belt-and-braces with the disabled button: never insert a duplicate link.
        if (linkedIds.has(rowKey) || pickInFlight.current) return;
        let detail: Record<string, unknown>;
        try {
            detail = attachJunctionDetail(m2m, parentRowId, linkValue);
        } catch (e) {
            setAttachPlanError(e as Error);
            return;
        }
        setAttachPlanError(null);
        pickInFlight.current = true;
        try {
            await attach.insert(detail);
        } catch {
            // insert() rejects on a failed attach; the message is already shown
            // via attach.error above. Swallow the rejection (no unhandled
            // promise) and keep the picker open so the user can retry — do NOT
            // invalidate or close as if it succeeded.
            return;
        } finally {
            pickInFlight.current = false;
        }
        await onLinked();
        onClose();
    }, [attach, m2m, parentRowId, linkedIds, onLinked, onClose]);

    if (planError) {
        return (
            <Dialog open onOpenChange={(o) => { if (!o) onClose(); }}>
                <DialogContent className="max-w-md">
                    <DialogHeader>
                        <DialogTitle>Add {target.label} link</DialogTitle>
                    </DialogHeader>
                    <p role="alert" className="text-sm text-destructive">Relationship misconfigured: {planError.message}</p>
                </DialogContent>
            </Dialog>
        );
    }

    return (
        <Dialog open onOpenChange={(o) => { if (!o) onClose(); }}>
            <DialogContent className="max-w-md">
                <DialogHeader>
                    <DialogTitle>Add {target.label} link</DialogTitle>
                </DialogHeader>
                <div className="flex items-center gap-2">
                    <Search className="size-4 text-muted-foreground" />
                    <Input autoFocus aria-label={`Search ${target.label}`} placeholder={`Search ${target.label}…`} value={search} onChange={(e) => setSearch(e.target.value)} />
                </div>
                {attachPlanError && <p role="alert" className="text-sm text-destructive">{attachPlanError.message}</p>}
                {attach.error && <p role="alert" className="text-sm text-destructive">{attach.error.message}</p>}
                <div className="max-h-72 overflow-auto border border-border rounded-md">
                    {isLoading && (
                        <div className="flex items-center gap-2 p-3 text-sm text-muted-foreground">
                            <Loader2 className="size-4 animate-spin" /> Loading…
                        </div>
                    )}
                    {!isLoading && rows.length === 0 && (
                        <div className="p-3 text-sm text-muted-foreground">No matches.</div>
                    )}
                    {rows.map((r, i) => {
                        // Identity (is this the same row?) and the link value (what
                        // gets written into the junction) are different things on a
                        // composite-PK target — keep them apart.
                        const rowKey = encodeRouteParts(identityColumns.map((c) => r[c]));
                        const linkValue = String(r[linkColumn] ?? '');
                        const label = r.label != null ? String(r.label) : rowKey;
                        const alreadyLinked = linkedIds.has(rowKey);
                        return (
                            <button
                                key={i}
                                type="button"
                                className="flex w-full items-center justify-between gap-2 text-left px-3 py-1.5 text-sm hover:bg-muted/50 disabled:opacity-50 disabled:hover:bg-transparent"
                                disabled={attach.isPending || alreadyLinked}
                                onClick={() => handlePick(rowKey, linkValue)}
                            >
                                <span className="truncate">{label}</span>
                                {alreadyLinked && (
                                    <span className="shrink-0 text-xs text-muted-foreground italic">Already linked</span>
                                )}
                            </button>
                        );
                    })}
                    {!isLoading && windowFull && (
                        <div className="px-3 py-1.5 text-xs text-muted-foreground italic border-t border-border">
                            {serverSearch
                                ? `Showing the first ${pickerLimit} matches — type to narrow.`
                                : `Showing the first ${pickerLimit} rows; some may not be listed.`}
                        </div>
                    )}
                </div>
            </DialogContent>
        </Dialog>
    );
}
