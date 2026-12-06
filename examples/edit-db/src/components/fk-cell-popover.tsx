import { useState, type ReactNode } from "react";
import { useQuery } from "@tanstack/react-query";
import { HoverCard, HoverCardTrigger, HoverCardContent } from "@/components/ui/hover-card";
import { useSchema } from "../hooks/useSchema";
import { useFetcher } from "../common/fetcher";
import { useEditorQueryKey } from '../lib/query-keys';
import type { Column, Join, Table } from "../types/schema";
import { buildFkEqFilter, coerceForGql, isComposite } from "../lib/fk";
import { getGraphQlType } from "../lib/query-builder";
import { formatColumnValue, DISPLAY_FORMAT_PREVIEW_KEY } from "../lib/format-value";
import { isLargeValueColumn } from "../lib/content-detect";

const MAX_PREVIEW_COLUMNS = 5;
const HOVER_OPEN_DELAY = 400;
const HOVER_CLOSE_DELAY = 200;

interface FkCellPopoverProps {
    tableName: string;
    fkValue: string | number;
    /**
     * The column on `tableName` whose value is `fkValue`. Callers pass the FK target
     * column from the join metadata (`destinationColumnNames[0]`). Using the target's
     * "primary key" column here is wrong for composite-PK and denormalized-FK targets.
     */
    filterColumn: string;
    /**
     * The full join descriptor. When the join is composite, the popover ignores
     * `fkValue`/`filterColumn` and builds an `{and: [...]}` filter from every
     * `sourceColumnNames` value on `sourceRow`. Single-FK callers can omit this.
     */
    join?: Join;
    /**
     * The host row that owns the FK cell. Required only for composite FKs so that
     * the popover can read all source-side column values to rebuild the filter.
     */
    sourceRow?: Record<string, unknown>;
    children: ReactNode;
}

function getPreviewColumns(columns: Column[]): Column[] {
    // Skip large-value (LOB) columns: a hover preview must never pull a
    // multi-megabyte payload for one tooltip row.
    return columns
        .filter((c) => !c.isPrimaryKey && !isLargeValueColumn(c))
        .slice(0, MAX_PREVIEW_COLUMNS);
}

function buildSinglePreviewQuery(tableName: string, columns: Column[], pkColumn: string, declType: string): string {
    const fields = columns.map((c) => c.name).join(" ");
    return `query FkPreview($id: ${declType}) { ${tableName}(filter: { ${pkColumn}: { _eq: $id } } limit: 1) { data { ${fields} } } }`;
}

function buildCompositePreviewQuery(tableName: string, columns: Column[], paramsDecl: string, filterText: string): string {
    const fields = columns.map((c) => c.name).join(" ");
    return `query FkPreview(${paramsDecl}) { ${tableName}(filter: ${filterText} limit: 1) { data { ${fields} } } }`;
}

interface PreviewPlan {
    query: string;
    variables: Record<string, unknown>;
    cacheKey: unknown;
}

/** Exported for tests: pure query-plan derivation with no React/query dependencies. */
export function buildPreviewPlan(
    tableName: string,
    destTable: Table,
    previewColumns: Column[],
    join: Join | undefined,
    sourceRow: Record<string, unknown> | undefined,
    fkValue: string | number,
    filterColumn: string,
): PreviewPlan | null {
    if (previewColumns.length === 0) return null;
    if (join && isComposite(join) && sourceRow) {
        const f = buildFkEqFilter(sourceRow, join, destTable);
        if (!f) return null;
        const paramsDecl = f.params.join(", ");
        return {
            query: buildCompositePreviewQuery(tableName, previewColumns, paramsDecl, f.filterText),
            variables: f.variables,
            cacheKey: f.variables,
        };
    }
    const lookupType = destTable.columns.find((c) => c.name === filterColumn)?.paramType ?? "Int";
    const declType = getGraphQlType(lookupType);
    // Declared type and coercion come from the same source so a Boolean/Float FK
    // isn't sent under a String declaration (a GraphQL validation error).
    const variables = { id: coerceForGql(fkValue, declType) };
    return {
        query: buildSinglePreviewQuery(tableName, previewColumns, filterColumn, declType),
        variables,
        // Include filterColumn: two FKs to the same target on different columns
        // can share a fkValue value but must not share a cache entry.
        cacheKey: `${filterColumn}:${fkValue}`,
    };
}

export function FkCellPopover({ tableName, fkValue, filterColumn, join, sourceRow, children }: FkCellPopoverProps) {
    const [open, setOpen] = useState(false);
    const schema = useSchema();
    const fetcher = useFetcher();
    const editorKey = useEditorQueryKey();

    const table = schema.findTable(tableName);
    const previewColumns = table ? getPreviewColumns(table.columns) : [];

    const plan = table
        ? buildPreviewPlan(tableName, table, previewColumns, join, sourceRow, fkValue, filterColumn)
        : null;

    const { data, isLoading, error } = useQuery({
        queryKey: editorKey('fkPreview', plan?.query, plan?.variables),
        queryFn: () => fetcher.query<Record<string, { data: Record<string, unknown>[] }>>(plan!.query, plan!.variables),
        enabled: open && !!plan,
        staleTime: 5 * 60 * 1000,
    });

    const record = data?.[tableName]?.data?.[0];

    return (
        <HoverCard openDelay={HOVER_OPEN_DELAY} closeDelay={HOVER_CLOSE_DELAY} open={open} onOpenChange={setOpen}>
            <HoverCardTrigger asChild>
                {children}
            </HoverCardTrigger>
            <HoverCardContent align="start" className="w-72">
                <div className="space-y-2">
                    <p className="text-sm font-semibold text-foreground">{table?.label ?? tableName}</p>
                    {isLoading && <p className="text-xs text-muted-foreground">Loading...</p>}
                    {record && (
                        <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-xs">
                            {previewColumns.map((col) => (
                                <div key={col.name} className="contents">
                                    <dt className="text-muted-foreground truncate">{col.label}</dt>
                                    <dd className="text-foreground truncate">{formatColumnValue(record[col.name], col, { formatKey: DISPLAY_FORMAT_PREVIEW_KEY })}</dd>
                                </div>
                            ))}
                        </dl>
                    )}
                    {/* A failed lookup is not a dangling key: say it failed, never "not found". */}
                    {error && (
                        <p role="alert" className="text-xs text-destructive">Could not load this record: {error.message}</p>
                    )}
                    {!isLoading && !error && !record && open && (
                        <p className="text-xs text-muted-foreground">Record not found</p>
                    )}
                </div>
            </HoverCardContent>
        </HoverCard>
    );
}
