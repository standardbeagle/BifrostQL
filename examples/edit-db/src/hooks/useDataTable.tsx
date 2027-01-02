import { useQuery } from "@tanstack/react-query";
import { Link, useNavigate, useSearchParams } from "../lib/router";
import { useCallback, useEffect, useMemo, useState } from "react";
import { useSchema } from "./useSchema";
import { useEditorConfig, type DefaultSort } from "./useEditorConfig";
import { Table, Column, Join, SchemaContextValue } from "../types/schema";
import { ColumnDef, ColumnFiltersState, SortingState } from "@tanstack/react-table";
import type { DataTableFeatures } from "../lib/table-features";
import { useFetcher } from "../common/fetcher";
import { useEditorQueryKey } from '../lib/query-keys';
import { DataTableColumnHeader } from "../components/data-table-column-header";
import { FkCellPopover } from "../components/fk-cell-popover";
import { PanelRight, List } from "lucide-react";
import type { DrillFrame } from "../lib/drill-stack";
import { Button } from "../components/ui/button";
import { HoverCard, HoverCardTrigger, HoverCardContent } from "../components/ui/hover-card";
import { ContentViewer } from "../components/content-viewer";
import { ImageAddressCell } from "../components/address-image";
import { imageAddressOf } from "../lib/image-address";
import { isJsonNullCell, useNullProbe } from "./useNullProbe";
import { EmptyValue, UnmatchedKey } from "../components/empty-value";
import { columnFormatter } from "../lib/format-value";
import { defaultColumnWidth } from "./useColumnSizingPersistence";
import { detectContentKind, isBinaryDbType, isDeferredGridColumn, isLargeValueColumn, isJsonColumn } from "../lib/content-detect";
import {
    getColumnFilterOperators,
    getRowPkValue,
    collectFilterErrors,
    serializeColumnFilters,
    deserializeColumnFilters,
    buildQuery,
    buildQueryRequest,
    exportableColumns,
    exportHeaders,
    getPkTypes,
    pickIndexedSortColumn,
    resolveDrillDown,
    unwrapDrillDownPage,
    canFlatFilterDrill,
    joinLabelColumn as joinLabelColumnOf,
    singleJoinSelection,
} from "../lib/query-builder";
import { rowIdOf, encodeRouteParts } from "../lib/row-id";
import { joinedRowLabel, ownRowLabel, hasOwnLabel } from "../lib/row-label";
import { isComposite, fkDestinationColumnFor, anchorJoinFor } from "../lib/fk";
import { exportAllRows, type ExportRunner } from "../lib/export";
import { GRID_SORT_PARAM, gridLabelSortLink, gridSortTokens, isSortableColumn, parseGridSort, serializeGridSort, type GridLabelSort } from "../lib/grid-sort";
import { readSortMembers, sortEnumTypeName, SORT_MEMBERS_QUERY, type SortMembersAnswer } from "@bifrostql/react";
import { fetchForeignLabels, gridForeignLabelLookup } from "../lib/foreign-labels";
import { buildGridGroupingRequest, buildGridGroupMemberRequest, DEFAULT_GROUPING_SORT, GRID_GROUP_BY_PARAM, GRID_GROUP_SUM_PARAM, groupingColumnFromUrl, groupingSumColumnFromUrl, readGroupingResult, withGroupingUrlParam, withoutGroupingUrlParams, type GridGroupMemberRequest, type GroupingRow, type GroupingSort } from "../lib/grid-grouping";

// Re-export for existing filter component imports.
export { getFilterOperators } from "../lib/query-builder";
export type { ColumnFilterValue } from "../lib/query-builder";

interface RowData {
    id?: number | string;
    [key: string]: unknown;
}

// Joined rows in GraphQL responses are aliased as `{ id: destCol }` for single-PK destinations.
// This returns the RAW single-column key: FkCellPopover sends it as the `_eq`
// variable, and a route-encoded value ("US%2FCA") never matches a stored row
// ("US/CA"). Encoding happens only at the route boundary — the Link below wraps
// it in encodeRouteParts, matching getRowPkValue's route contract with
// parsePkRoute. Composite-PK destinations come back with every PK column
// verbatim and keep their rowIdOf-encoded route (the popover rebuilds its
// filter from the source row and ignores fkValue for composite joins).
//
// The destination schema is REQUIRED. `row.id` is that GraphQL alias, not a column
// named "id", and it only carries row identity once we know the destination table
// has exactly one PK column. Without the schema neither fact is known, so the old
// unconditional `encodeRouteParts([row.id])` fallback was a guess that produced a
// confident link to /undefined/<whatever>. Returning "" makes the caller decide.
// Exported for tests.
export function getJoinedRowPkValue(row: RowData | undefined, joinSchema: Table | undefined): string {
    if (!row || !joinSchema) return "";
    if ((joinSchema.primaryKeys?.length ?? 0) <= 1) {
        const value = row?.id;
        return value === null || value === undefined ? "" : String(value);
    }
    return rowIdOf(row as Record<string, unknown>, joinSchema, 0);
}

// The text a foreign-key cell shows for its joined row: row-label.ts's
// joinedRowLabel, the one label resolution the forms and breadcrumb share.
// Re-exported under its old name for tests.
export { joinedRowLabel as getJoinedRowLabel } from "../lib/row-label";

/**
 * Clamp a page index into the valid [0, pageCount-1] range. Guards against a
 * stale/out-of-range page (e.g. "page 2 of 1" after switching to a smaller
 * table or when the row count shrinks).
 */
export function clampPageIndex(pageIndex: number, pageCount: number): number {
    const maxPageIndex = Math.max(0, pageCount - 1);
    if (pageIndex < 0) return 0;
    if (pageIndex > maxPageIndex) return maxPageIndex;
    return pageIndex;
}

/**
 * Reconcile in-memory column-filter state with the URL `cf` param, which is the
 * source of truth. Returns `prev` unchanged when it already serializes to the
 * same string as `cfParam` — this both preserves referential identity (no
 * needless re-render) and stops the setState → syncFiltersToUrl → cfParam →
 * effect cycle from looping on our own writes. Otherwise it deserializes the URL
 * value so browser back/forward and table switches (which drop the query string)
 * drive the filters instead of leaving stale state behind.
 */
export function reconcileColumnFiltersFromUrl(
    prev: ColumnFiltersState,
    cfParam: string,
): ColumnFiltersState {
    return serializeColumnFilters(prev) === cfParam ? prev : deserializeColumnFilters(cfParam);
}

export function getMultiJoinRows(row: RowData, join: Join): RowData[] {
    const fieldName = join.fieldName ?? join.destinationTable;
    // Multi-join fields come back as a paged page object ({ total, data: [...] }),
    // not a bare array — see buildMultiJoinFields. `data` is capped at the preview
    // limit; use getMultiJoinTotal for the true count.
    const page = row[fieldName] as { data?: RowData[] } | undefined;
    return page?.data ?? [];
}

/**
 * Reads the joined parent object a single-link column renders.
 *
 * Keyed on the join's FIELD name, not its destination table: a table that
 * references the same target through several foreign keys has one field per key
 * (billing_address, shipping_address) and no field named for the table, so a
 * lookup by table name finds nothing and the cell renders as null. Mirrors
 * getMultiJoinRows, which has always had to do this for aliased child
 * collections.
 */
export function getSingleJoinRow(row: RowData, join: Join): RowData | undefined {
    const fieldName = join.fieldName ?? join.destinationTable;
    return row[fieldName] as RowData | undefined;
}

export function getMultiJoinTotal(row: RowData, join: Join): number {
    const fieldName = join.fieldName ?? join.destinationTable;
    const page = row[fieldName] as { total?: number; data?: RowData[] } | undefined;
    return page?.total ?? page?.data?.length ?? 0;
}

/**
 * Build the `meta` bag every column def carries: the sort field, param type,
 * filter operators, and the source column, plus any FK/dbType `extra` the
 * specific column kind needs. Centralizing this keeps the per-kind builders
 * from drifting on the common keys.
 */
function columnMeta(c: Column, operators: string[], extra: Record<string, unknown> = {}): Record<string, unknown> {
    return { sortField: c.name, paramType: c.paramType, filterOperators: operators, column: c, ...extra };
}

/**
 * A relation header with its role word ("Parent", "Child") in front, unless the
 * label already starts with it: `parent_category_id` is "Parent Category Id",
 * and prefixing it gave "Parent Parent Category Id" (R1-13).
 * Exported for tests.
 */
export function relationHeaderLabel(role: string, label: string): string {
    const first = label.trim().split(/[\s_-]+/)[0] ?? '';
    return first.toLowerCase() === role.toLowerCase() ? label : `${role} ${label}`;
}

/**
 * Column def for a single-join anchor column — the FK cell renders a popover +
 * link to the joined record and (optionally) a "open in side column" button.
 */
function buildJoinColumn(
    c: Column,
    anchorJoin: Join,
    table: Table,
    schema: SchemaContextValue,
    operators: string[],
    onOpenColumn?: (panel: DrillFrame) => void,
): ColumnDef<DataTableFeatures, RowData, unknown> {
    const joinSchema = schema.findTable(anchorJoin.destinationTable);
    const joinLabelColumn = joinLabelColumnOf(schema, anchorJoin);
    const composite = isComposite(anchorJoin);
    const format = columnFormatter(c);
    // Whether the grid query selects this key's linked row (buildDataColumns
    // selects the key alone when the target has no key columns).
    const linkSelected = singleJoinSelection(anchorJoin, joinSchema) !== null;
    // The destination column this FK column points at. A composite FK has no
    // single one: a single-column dropdown would filter on that column alone,
    // matching rows of other tuples. Its anchor gets the tuple filter instead
    // (fkSourceColumns/fkDestinationColumns), which filters on every FK column.
    const fkColumn = composite ? null : fkDestinationColumnFor(anchorJoin, c.name);
    // Self-referential FK: column points back at the same table
    // (e.g. categories.parent_id -> categories.id). Label it clearly
    // so users know the FK means "parent" rather than an unrelated
    // join.
    const isSelfReference = anchorJoin.destinationTable === table.name;
    const headerTitle = isSelfReference ? relationHeaderLabel('Parent', c.label) : c.label;
    return {
        id: c.name,
        accessorKey: c.name,
        header: ({ column, table: t }) => <DataTableColumnHeader column={column} table={t} title={headerTitle} />,
        enableSorting: true,
        meta: columnMeta(c, operators, {
            joinTable: anchorJoin.destinationTable,
            joinLabelColumn,
            joinFkColumn: fkColumn ?? undefined,
            isSelfReference,
            isCompositeFk: composite,
            fkSourceColumns: composite ? anchorJoin.sourceColumnNames : undefined,
            fkDestinationColumns: composite ? anchorJoin.destinationColumnNames : undefined,
        }),
        cell: ({ row }) => {
            const joined = getSingleJoinRow(row.original, anchorJoin);
            if (!joined) {
                // The grid selects the key beside its link (buildDataColumns),
                // so a missing link is one of three things, told apart here:
                // the key is NULL; the key names no linked row (an orphan, T-07:
                // it read NULL, hiding the data issue); or the grid selected no
                // link at all (a target with no key columns) and the key is all
                // there is to show.
                const value = row.original[c.name];
                if (value === null || value === undefined) return <EmptyValue kind="null" />;
                if (!linkSelected) return format(value);
                const keyParts = (anchorJoin.sourceColumnNames ?? [c.name]).map((name) => row.original[name]);
                // A composite key with a NULL part references no row (MATCH SIMPLE).
                if (keyParts.some((part) => part === null || part === undefined)) return format(value);
                return <UnmatchedKey value={composite ? undefined : value} paramType={c.paramType} tableLabel={joinSchema?.label ?? anchorJoin.destinationTable}>{format(value)}</UnmatchedKey>;
            }
            const joinedPk = getJoinedRowPkValue(joined, joinSchema);
            // The destination table is not in the schema (or the row carries no
            // key), so there is no route to link to. Show the label as plain text
            // rather than a link that navigates nowhere useful.
            const joinedLabel = joinedRowLabel(joined, joinSchema);
            if (!joinedPk) return <>{joinedLabel}</>;
            // Route boundary: single-column keys arrive RAW from
            // getJoinedRowPkValue and are encoded here; composite keys are
            // already the rowIdOf-encoded route (each part pre-encoded), so
            // encoding again would double-encode the '%' into '%25'. The drill
            // frame's filterId is a route too (TableView `id` -> buildPkEqVariables
            // decodes it), so it carries joinedRoute, not the raw key.
            const joinedRoute = composite ? joinedPk : encodeRouteParts([joinedPk]);
            return (
                // The link and its preview (a portal, which React still bubbles
                // through here) must not also select the row.
                <span className="group/fk inline-flex items-center gap-0.5" onClick={(e) => e.stopPropagation()}>
                    <FkCellPopover
                        tableName={anchorJoin.destinationTable}
                        fkValue={joinedPk}
                        // A composite FK previews through join + sourceRow instead.
                        filterColumn={fkColumn ?? ''}
                        join={anchorJoin}
                        sourceRow={row.original as Record<string, unknown>}
                    >
                        <Link to={"/" + joinSchema?.name + "/" + joinedRoute} className="text-primary hover:text-primary/80 hover:underline">
                            {joinedLabel}
                        </Link>
                    </FkCellPopover>
                    {onOpenColumn && (
                        <Button
                            variant="ghost"
                            size="icon-sm"
                            className="opacity-0 group-hover/fk:opacity-100 size-5 shrink-0"
                            onClick={(e) => {
                                e.stopPropagation();
                                onOpenColumn({
                                    tableName: anchorJoin.destinationTable,
                                    filterId: joinedRoute,
                                    // The breadcrumb names the row by its label;
                                    // a key-labelled table keeps `#key`.
                                    filterLabel: hasOwnLabel(joinSchema) ? joinedLabel || undefined : undefined,
                                });
                            }}
                            aria-label="Open in side column"
                            data-print="hide"
                            title="Open in side column"
                        >
                            <PanelRight className="size-3" />
                        </Button>
                    )}
                </span>
            );
        },
    };
}

/**
 * Column def for a non-anchor column: a composite-FK member (scalar value with
 * FK header context), a long-text/
 * binary/JSON content viewer, or a plain scalar.
 */
function buildScalarColumn(
    c: Column,
    memberJoin: Join | undefined,
    table: Table,
    schema: SchemaContextValue,
    operators: string[],
    onExpandContent?: (rowIndex: number, columnName: string) => void,
): ColumnDef<DataTableFeatures, RowData, unknown> {
    // Resolved once per column: the cells below only look it up and format.
    const format = columnFormatter(c);

    if (memberJoin) {
        // Secondary composite-FK column — value renders as a scalar but the
        // header should advertise the FK relation so users can hover for context.
        const joinLabelColumn = joinLabelColumnOf(schema, memberJoin);
        const isSelfReference = memberJoin.destinationTable === table.name;
        return {
            id: c.name,
            accessorFn: (row) => (c.name ? String(row?.[c.name] ?? "") : ""),
            cell: ({ row }) => format(row.original[c.name]),
            header: ({ column, table: t }) => <DataTableColumnHeader column={column} table={t} title={c.label} />,
            enableSorting: true,
            meta: columnMeta(c, operators, {
                dbType: c.dbType,
                joinTable: memberJoin.destinationTable,
                joinLabelColumn,
                // A member column only exists on a composite FK, which has no single
                // destination column to list (see buildJoinColumn): no FK dropdown.
                joinFkColumn: undefined,
                isSelfReference,
                isCompositeFk: true,
                isCompositeFkMember: true,
            }),
        };
    }

    // Large values render through the content viewer: large text inline, truncated,
    // with an expander; large binary as a fetch-on-demand badge (isDeferredGridColumn).
    // Every binary column does, large or not: its value is base64, which a plain
    // cell printed as text with no way into the image/file viewer (T-06). Ordinary
    // strings (Postgres text / SQLite TEXT, see isLargeValueColumn) render as plain
    // cells.
    const imageCell = (value: unknown, rowIndex: number) => {
        const address = onExpandContent ? imageAddressOf(value, c) : null;
        return address ? <ImageAddressCell address={address} onOpen={() => onExpandContent!(rowIndex, c.name)} /> : null;
    };

    const useContentViewer = isLargeValueColumn(c) || isJsonColumn(c) || isBinaryDbType(c.dbType);

    if (useContentViewer) {
        return {
            id: c.name,
            accessorFn: (row) => (c.name ? String(row?.[c.name] ?? "") : ""),
            header: ({ column, table: t }) => <DataTableColumnHeader column={column} table={t} title={c.label} />,
            // The database cannot ORDER BY a blob, long text or JSON: the arrow
            // was offered, the read refused the sort, and the grid dropped the
            // sort it had (H-38). A small binary column still sorts.
            enableSorting: isSortableColumn(c),
            meta: columnMeta(c, operators, { dbType: c.dbType }),
            cell: ({ row }) => imageCell(row.original[c.name], row.index) ?? (
                <ContentViewer
                    value={row.original[c.name]}
                    dbType={c.dbType}
                    jsonNull={isJsonNullCell(row.original, c.name)}
                    // Large binary values are excluded from the grid SELECT, so a
                    // missing value means "not fetched", not NULL. Large text is
                    // selected: its NULL is NULL.
                    deferred={isDeferredGridColumn(c)}
                    onExpand={onExpandContent ? () => onExpandContent(row.index, c.name) : undefined}
                />
            ),
        };
    }

    return {
        id: c.name,
        accessorFn: (row) => (c.name ? String(row?.[c.name] ?? "") : ""),
        // Structured content is detected per VALUE, not only per column type:
        // JSON/XML/PHP-serialized text living in an ordinary string column (the
        // common SQLite/PostgreSQL TEXT pattern) gets the content viewer — hover
        // preview and expand — exactly like a natively-typed JSON column. Plain
        // values keep the ordinary inline rendering.
        cell: ({ row }) => {
            const raw = row.original[c.name];
            const image = imageCell(raw, row.index);
            if (image) return image;
            if (typeof raw === 'string' && raw.length > 1) {
                const kind = detectContentKind(raw);
                if (kind === 'json' || kind === 'xml' || kind === 'php-serialized') {
                    return (
                        <ContentViewer
                            value={raw}
                            dbType={c.dbType}
                            onExpand={onExpandContent ? () => onExpandContent(row.index, c.name) : undefined}
                        />
                    );
                }
            }
            return format(raw);
        },
        header: ({ column, table: t }) => <DataTableColumnHeader column={column} table={t} title={c.label} />,
        enableSorting: true,
        meta: columnMeta(c, operators, { dbType: c.dbType }),
    };
}

/** Exported for tests: the grid's column defs for a table. */
export const getTableColumns = (table: Table, schema: SchemaContextValue, onExpandContent?: (rowIndex: number, columnName: string) => void, onOpenColumn?: (panel: DrillFrame) => void): ColumnDef<DataTableFeatures, RowData, unknown>[] => {
    if (!table || !schema) return [];

    const dataColumns: ColumnDef<DataTableFeatures, RowData, unknown>[] = table.columns
        .map((c: Column): ColumnDef<DataTableFeatures, RowData, unknown> => {
            // A column "anchors" a single-join when it is the first source column of the FK.
            // Composite-FK members beyond the first still belong to the same join — tag them
            // for header tooltip but render as scalar (the join data only attaches to the anchor).
            const anchorJoin = anchorJoinFor(table.singleJoins, c.name);
            const memberJoin = !anchorJoin
                ? table.singleJoins.find((j: Join) => (j.sourceColumnNames ?? []).includes(c.name))
                : undefined;
            const operators = getColumnFilterOperators(c);

            const def = anchorJoin
                ? buildJoinColumn(c, anchorJoin, table, schema, operators, onOpenColumn)
                : buildScalarColumn(c, memberJoin, table, schema, operators, onExpandContent);
            // Each column starts wide enough for what its cells show (R2-17).
            return { size: defaultColumnWidth(c), ...def };
        });

    const multiJoinColumns: ColumnDef<DataTableFeatures, RowData, unknown>[] = table.multiJoins
        .map((j: Join): ColumnDef<DataTableFeatures, RowData, unknown> => {
            const joinTable = schema.findTable(j.destinationTable);
            const labelCol = joinLabelColumnOf(schema, j);
            // Self-referential multi-join (e.g. child categories pointing back
            // at the same categories table) — prefix with "Child" so the user
            // can tell it apart from the "Parent" single-join column.
            const isSelfReference = j.destinationTable === table.name;
            const headerLabel = isSelfReference
                ? relationHeaderLabel('Child', joinTable?.label ?? j.destinationTable)
                : joinTable?.label ?? j.destinationTable;
            return {
                id: `join_${j.fieldName ?? j.destinationTable}`,
                header: headerLabel,
                enableSorting: false,
                enableHiding: true,
                cell: ({ row }) => {
                    const parentPk = getRowPkValue(row.original, table, row.index);
                    const children = getMultiJoinRows(row.original, j);
                    // True count from the paged `total`; `children` is capped at the
                    // preview limit so the badge stays right without over-fetching.
                    const count = getMultiJoinTotal(row.original, j);
                    if (count === 0) {
                        return <span className="text-muted-foreground">—</span>;
                    }
                    const titles = children.slice(0, 10).map(c => String((labelCol && c[labelCol]) ?? '')).filter(Boolean);
                    const joinLabel = joinTable?.label ?? j.destinationTable;
                    return (
                        // As the foreign-key cell: the count and its preview do not select the row.
                        <span className="group/fk inline-flex items-center gap-1" onClick={(e) => e.stopPropagation()}>
                            <HoverCard openDelay={300} closeDelay={100}>
                                <HoverCardTrigger asChild>
                                    <Link
                                        to={"/" + joinTable?.name + "/from/" + table.name + "/" + parentPk}
                                        className="inline-flex items-center gap-1 rounded-full border border-border bg-muted/40 px-2 py-0.5 text-xs font-medium text-primary hover:bg-muted hover:border-primary/40 transition-colors"
                                    >
                                        <List className="size-3" data-print="hide" />
                                        {count}
                                    </Link>
                                </HoverCardTrigger>
                                <HoverCardContent align="start" sideOffset={6} className="w-auto max-w-xs p-3">
                                    <div className="flex items-center gap-2 border-b pb-2 mb-2">
                                        <List className="size-3.5 text-primary" />
                                        <span className="text-xs font-semibold text-foreground">
                                            {count} {joinLabel}
                                        </span>
                                    </div>
                                    <ul className="space-y-0.5 text-xs text-foreground">
                                        {titles.map((t, i) => (
                                            <li key={i} className="truncate">{t}</li>
                                        ))}
                                        {count > 10 && (
                                            <li className="text-muted-foreground italic">… and {count - 10} more</li>
                                        )}
                                    </ul>
                                </HoverCardContent>
                            </HoverCard>
                            {onOpenColumn && (
                                <Button
                                    variant="ghost"
                                    size="icon-sm"
                                    className="opacity-40 group-hover/fk:opacity-100 size-5 shrink-0 transition-opacity"
                                    onClick={(e) => {
                                        e.stopPropagation();
                                        onOpenColumn({
                                            tableName: j.destinationTable,
                                            filterTable: table.name,
                                            filterId: parentPk,
                                            filterLabel: ownRowLabel(row.original, table),
                                            // Composite multi-joins fall back to the nested-parent
                                            // filter path so all parent PK columns participate.
                                            ...(isComposite(j)
                                                ? {}
                                                : { filterColumn: j.destinationColumnNames[0] }),
                                        });
                                    }}
                                    aria-label="Open in side column"
                                    data-print="hide"
                                    title="Open in side column"
                                >
                                    <PanelRight className="size-3" />
                                </Button>
                            )}
                        </span>
                    );
                },
            };
        });

    return [...dataColumns, ...multiJoinColumns];
}

type QueryData = Record<string, unknown>;

/**
 * Return type for the useDataTable hook.
 * @interface UseDataTableResult
 */
interface UseDataTableResult {
    /** Column definitions for the table */
    columns: ColumnDef<DataTableFeatures, RowData, unknown>[];
    /** Current sorting state */
    sorting: SortingState;
    /** Active column filters */
    columnFilters: ColumnFiltersState;
    /** Primary-key column names in declaration order (empty when the table has no PK). */
    primaryKeys: string[];
    /** Current page index (0-based) */
    pageIndex: number;
    /** Number of rows per page */
    pageSize: number;
    /** Total number of pages */
    pageCount: number;
    /** Current page data rows */
    rows: RowData[];
    /** Total matching rows for the active filter/sort (across all pages). */
    totalRows: number;
    /** Server aggregate rows for URL-selected grouping; never derived from the page. */
    grouping: { column: Column; sumColumn: Column | null; rows: GroupingRow[]; truncated: boolean; loading: boolean; error: Error | null; sort: GroupingSort; onSortChange: (sort: GroupingSort) => void; memberRequest: (value: unknown) => GridGroupMemberRequest } | null;
    /**
     * Export the FULL result set for the current filters + sort, paging through
     * the same fetcher/query — not just the visible page. Null when there is no
     * active query/table to export.
     */
    exportRows: ExportRunner;
    /** Whether data is currently loading (no rows to show yet) */
    loading: boolean;
    /**
     * A refresh is in flight while previous rows remain on screen as
     * placeholder data (page turn, sort, filter change). Drives the grid's
     * in-flight indicator; `loading` alone blanks the rows.
     */
    fetching: boolean;
    /** Error object if the query failed */
    error: Error | null;
    /** Update sorting state */
    onSortingChange: (sorting: SortingState) => void;
    /** Update column filters */
    onColumnFiltersChange: (filters: ColumnFiltersState) => void;
    /** Update page index */
    onPageIndexChange: (pageIndex: number) => void;
    /** Update page size */
    onPageSizeChange: (pageSize: number) => void;
    /** Rewrites only the URL-owned grouping parameter. */
    onGroupingChange: (columnName: string | null) => void;
    onGroupingSumChange: (columnName: string | null) => void;
    /** Removes the header quick search (the URL `filter` param) alone. */
    onClearQuickSearch: () => void;
    /** Removes every column filter and the quick search in one URL write. */
    onClearAllFilters: () => void;
}

/**
 * Hook for managing data table state including sorting, filtering, and pagination.
 * 
 * Automatically builds GraphQL queries based on table schema and current state,
 * handles data fetching via React Query, and provides column definitions with
 * proper rendering for foreign keys, dates, and content fields.
 * 
 * @example
 * ```tsx
 * const {
 *   columns,
 *   rows,
 *   loading,
 *   pageIndex,
 *   pageCount,
 *   onSortingChange,
 *   onPageIndexChange,
 * } = useDataTable(table, id, filterTable);
 * ```
 * 
 * @param table - Table schema definition
 * @param id - Optional row ID for filtering to a specific row
 * @param filterTable - Optional parent table name for relationship filtering
 * @param filterColumn - Optional column name for explicit FK filtering
 * @param onExpandContent - Callback when content expansion is requested
 * @param onOpenColumn - Callback when opening a side panel column
 * @returns Data table state and control functions
 */
/**
 * The sort a grid opens with, from the host's `defaultSort` config: the table's
 * own entry wins over `"*"`. Empty when nothing is configured, when the named
 * column is not on the table, or when it cannot drive an ORDER BY (blob/JSON),
 * so the caller falls back to its positional default instead of erroring the
 * first query.
 */
export function resolveConfiguredSort(
    table: Table | null,
    defaultSort: Record<string, DefaultSort> | undefined,
): SortingState {
    if (!table || !defaultSort) return [];
    const entry = defaultSort[table.name] ?? defaultSort['*'];
    if (!entry) return [];
    const column = table.columns.find((c) => c.name === entry.column);
    if (!column || !isSortableColumn(column)) return [];
    return [{ id: column.name, desc: entry.desc === true }];
}

/** How a {@link useDataTable} caller sizes its pages. */
export interface UseDataTableOptions {
    /**
     * The grid reports its page size (the rows that fit, `DataTable`'s default
     * "Fit" mode) through `onPageSizeChange` once it has measured itself, so no
     * read goes out until then. Without this, the first read used the 50-row
     * default and the fitted size replaced it a frame later: every table open
     * sent its read twice and aborted the first (UI-028).
     */
    waitForPageSize?: boolean;
    /**
     * This grid is the one the route opened, so the header's quick search in
     * the URL is its own, even when the route scopes it by `id`.
     */
    routeGrid?: boolean;
}

export function useDataTable(table: Table | null, id?: string, filterTable?: string, filterColumn?: string, onExpandContent?: (rowIndex: number, columnName: string) => void, onOpenColumn?: (panel: DrillFrame) => void, options?: UseDataTableOptions): UseDataTableResult {
    const { search } = useSearchParams();
    const navigate = useNavigate();
    // A grid scoped by `id` (a drill child grid, or a by-key lookup) shows a
    // different row set than the main grid, which owns the URL's cf, gb and gs
    // params. It reads none of them and keeps its column filters in local
    // state: the main grid's filters name the main table's columns, and a
    // drill grid's filters written to `cf` would filter the main grid too.
    // `filter`, the header's quick search, is written for the table of the open
    // route, so the grid that route scopes reads it, inside its scope.
    const scopedById = !!id;
    const readsQuickSearch = !scopedById || !!options?.routeGrid;
    const filterString = readsQuickSearch ? search.get('filter') ?? '' : '';
    const cfParam = scopedById ? '' : search.get('cf') ?? '';
    const gbParam = scopedById ? null : search.get('gb');
    const gsParam = scopedById ? null : search.get('gs');
    // The main grid's sort lives in the URL (`sort=title:desc,id:asc`), like its
    // filters, so a link or Back restores it. Absent means the configured
    // opening sort; present but empty means the viewer cleared it.
    const sortParam = scopedById ? null : search.get(GRID_SORT_PARAM);
    const schema = useSchema();
    const fetcher = useFetcher();
    const editorKey = useEditorQueryKey();

    const { defaultSort } = useEditorConfig();
    // The host's configured opening sort (e.g. newest-first). Seeding the
    // sorting STATE rather than only the query keeps the column header arrow in
    // step with what the server was actually asked for.
    const configuredSort = useMemo(() => resolveConfiguredSort(table, defaultSort), [table, defaultSort]);
    // A scoped grid keeps its sort in local state, as it does its filters.
    const [localSorting, setLocalSorting] = useState<SortingState>(configuredSort);
    const urlSorting = useMemo(
        () => sortParam === null ? configuredSort : parseGridSort(sortParam, table),
        [sortParam, configuredSort, table],
    );
    const sorting = scopedById ? localSorting : urlSorting;
    const [groupingSort, setGroupingSort] = useState<GroupingSort>(DEFAULT_GROUPING_SORT);
    const [columnFilters, setColumnFilters] = useState<ColumnFiltersState>(() => deserializeColumnFilters(cfParam));
    const [pageIndex, setPageIndex] = useState(0);
    const [pageSize, setPageSize] = useState(50);
    // False until the grid reports its page size, when the caller asked to wait.
    // Not reset on a table switch: the grid stays mounted and keeps its size.
    const [pageSizeKnown, setPageSizeKnown] = useState(!options?.waitForPageSize);

    // Reset sort and pagination when the table changes. Column filters are NOT
    // reset here — they are owned by the URL `cf` param (see the effect below),
    // which the table switch clears by dropping the query string, so resetting
    // the state here too would fight the source-of-truth reconciliation.
    const [sortTable, setSortTable] = useState(table);
    if (table && table !== sortTable) {
        setSortTable(table);
        if (localSorting !== configuredSort) setLocalSorting(configuredSort);
        if (groupingSort !== DEFAULT_GROUPING_SORT) setGroupingSort(DEFAULT_GROUPING_SORT);
        if (pageIndex !== 0) setPageIndex(0);
        // A scoped grid's filters are local state, so nothing else clears them.
        if (scopedById && columnFilters.length > 0) setColumnFilters([]);
    }

    // Keep column-filter state reconciled with the URL `cf` param. Without this,
    // cfParam only seeded the initial state, so browser back/forward (which
    // restores a path whose cf differs from the last in-memory state) and table
    // switches (which drop cf) left the grid showing stale filters — or filters
    // belonging to a different table. Reconciled while rendering, so the state
    // never commits out of step with the URL.
    const [reconciledCf, setReconciledCf] = useState(cfParam);
    if (!scopedById && reconciledCf !== cfParam) {
        setReconciledCf(cfParam);
        setColumnFilters((prev) => reconcileColumnFiltersFromUrl(prev, cfParam));
    }

    // Filters that actually DRIVE the query are derived from the URL `cf` param
    // (the source of truth), not from the reconciled state above, so a local
    // filter edit that has not reached the URL yet never drives a fetch on its
    // own. When two tables share a column name (id, name, created_at, ...) a
    // stale filter would otherwise leak into the new table's query.
    const effectiveColumnFilters = useMemo(
        () => scopedById ? columnFilters : reconcileColumnFiltersFromUrl(columnFilters, cfParam),
        [scopedById, columnFilters, cfParam],
    );
    // gb is URL-owned just like cf, and a grouping column is meaningful only
    // within its source table. On a table switch the gb value carried over is
    // remembered as stale: it is ignored (no grouping request, even for a
    // same-named column) until the effect below drops it from the URL, so
    // Back/Forward cannot reapply it to a new schema. A gb set after that is
    // honoured normally.
    const [seenGrouping, setSeenGrouping] = useState({ table: table?.name, gb: gbParam });
    const [staleGbParam, setStaleGbParam] = useState<string | null>(null);
    // Carried over means unchanged by the switch: a gb that arrives with its
    // table (Back, a link) is that table's own.
    const carriedOver = seenGrouping.table !== table?.name && gbParam === seenGrouping.gb;
    if (seenGrouping.table !== table?.name || seenGrouping.gb !== gbParam) {
        setSeenGrouping({ table: table?.name, gb: gbParam });
        setStaleGbParam(carriedOver ? gbParam : null);
    }
    const groupingSuppressed = carriedOver || (gbParam !== null && gbParam === staleGbParam);
    const groupingColumn = useMemo(
        () => groupingSuppressed ? null : groupingColumnFromUrl(gbParam, table),
        [groupingSuppressed, gbParam, table],
    );
    const groupingSumColumn = useMemo(
        () => groupingSuppressed ? null : groupingSumColumnFromUrl(gsParam, table),
        [groupingSuppressed, gsParam, table],
    );
    useEffect(() => {
        if (gbParam === null || gbParam !== staleGbParam) return;
        const params = withoutGroupingUrlParams(search);
        const qs = params.toString();
        navigate(qs ? `?${qs}` : '?');
    }, [gbParam, staleGbParam, search, navigate]);

    // The default sort must land on a SORTABLE column. The old fallback used the
    // literal first column, so a table whose leading column is a blob/varbinary,
    // long-text, or xml field errored the very first query (those types can't be
    // ORDER BY'd). Prefer the first PK column, else the first non-heavy column, else
    // the first column as a last resort.
    const defaultSortColumn = useMemo(() => {
        if (!table) return 'id';
        const pk = getPkTypes(table)[0]?.name;
        if (pk && table.columns.some((c) => c.name === pk)) return pk;
        // No PK: prefer the leading column of an index (clustered first — it is
        // the physical row order — then unique, then any). An arbitrary column
        // forces the database to re-sort the whole table on EVERY page: observed
        // 8.7s/page on a 13M-row keyless table vs milliseconds on an indexed one.
        const indexed = pickIndexedSortColumn(table, isSortableColumn);
        if (indexed) return indexed;
        const sortable = table.columns.find(isSortableColumn);
        return sortable?.name ?? table.columns.at(0)?.name ?? 'id';
    }, [table]);

    // A foreign-key column shows its linked row's label, so it sorts by that
    // label (the server's `<link>__<label>` member, then the key). It used to
    // sort by the key: Orders by Customer came back in customer-id order under
    // a column of names. Whether the server offers the member is its sort
    // enum's to say, read once per table, only when such a column sorts; the
    // page waits for that answer instead of loading in key order first. On an
    // error (introspection off) the column sorts by its key, as before.
    const linkFor = useCallback((columnId: string) => gridLabelSortLink(table, schema, columnId), [table, schema]);
    const sortEnum = table ? sortEnumTypeName(table.graphQlName) : null;
    const wantsLabelSort = !!sortEnum && sorting.some((s) => linkFor(s.id) !== null);
    const sortMembersQuery = useQuery({
        queryKey: editorKey('sortMembers', SORT_MEMBERS_QUERY, { name: sortEnum }),
        queryFn: ({ signal }) => fetcher.query<SortMembersAnswer>(SORT_MEMBERS_QUERY, { name: sortEnum }, { signal }),
        enabled: wantsLabelSort,
        staleTime: Infinity,
        retry: false,
    });
    const sortMembers = useMemo(() => readSortMembers(sortMembersQuery.data), [sortMembersQuery.data]);
    const labelSortSettled = !wantsLabelSort || sortMembersQuery.isSuccess || sortMembersQuery.isError;
    const labelSort = useMemo<GridLabelSort>(() => ({ linkFor, members: sortMembers }), [linkFor, sortMembers]);

    // Every sort key goes to the server, in priority order: one ORDER BY key each
    // (the server adds the primary key as the final tie-break). Only the first
    // key used to be sent, so a multi-column sort silently ordered by one.
    const appliedSort = useMemo(
        () => gridSortTokens(sorting, table, defaultSortColumn, labelSort),
        [sorting, table, defaultSortColumn, labelSort],
    );

    // The document and its key/filter variables come from one builder: the
    // grid's filters travel as ONE `$filter` value (a TableFilter<T>Input), the
    // row key as typed `$id`/`$pk_*` variables. Memoized because its variables'
    // OBJECT IDENTITY feeds `queryVariables` and so the react-query key.
    const request = useMemo(
        () => buildQueryRequest(table!, schema, filterString, effectiveColumnFilters, id, filterTable, filterColumn),
        [table, schema, filterString, effectiveColumnFilters, id, filterTable, filterColumn]
    );
    const query = request?.query ?? null;

    // A filter that cannot be turned into a predicate used to be dropped silently:
    // buildQuery emitted the UNFILTERED table, the grid rendered every row, and the
    // filter UI (chips, "Clear all") still asserted the filter was applied. A
    // select-all + Delete over that view deletes rows the user believed were
    // filtered out. buildQuery now returns null in that case; report why, so the
    // grid shows the reason instead of a plausible-looking wrong result set.
    const filterError = useMemo(() => {
        if (!table) return null;
        const reasons = collectFilterErrors(table, filterString, effectiveColumnFilters);
        if (reasons.length === 0) return null;
        return new Error(`These rows can't be shown because the filter can't be applied: ${reasons.join(' ')}`);
    }, [table, filterString, effectiveColumnFilters]);

    const offset = pageIndex * pageSize;

    const queryVariables = useMemo(() => ({
        sort: appliedSort,
        limit: pageSize,
        offset,
        ...request?.variables,
    }), [appliedSort, pageSize, offset, request]);

    const readable = !!query && !!table && appliedSort.length > 0 && labelSortSettled;
    const { isLoading, isFetching, error, data } = useQuery({
        queryKey: editorKey('tableData', query, queryVariables),
        meta: { table: table?.name },
        queryFn: ({ signal }) => fetcher.query<QueryData>(query!, queryVariables, { signal }),
        enabled: readable && pageSizeKnown,
        // Keep the previous rows on screen while the next page/sort/filter loads
        // (no blank "Loading..." flash) — but only within the SAME table. On a
        // table switch, drop the placeholder so the new table's columns don't
        // render over the old table's rows (and stale total/pageCount).
        placeholderData: (previousData, previousQuery) => {
            const prevTable = previousQuery?.meta?.table;
            return prevTable === table?.name ? previousData : undefined;
        },
    });

    const groupingRequest = useMemo(
        // No grouping while a filter can't be applied: the grid shows that
        // error instead of rows, and the builder refuses the same filters.
        () => table && groupingColumn && !filterError
            ? buildGridGroupingRequest(table, groupingColumn, effectiveColumnFilters, filterString, schema.maxQueryRows, groupingSumColumn, groupingSort)
            : null,
        [table, groupingColumn, groupingSumColumn, effectiveColumnFilters, filterString, groupingSort, filterError, schema.maxQueryRows],
    );
    // A bucket of a foreign key the grid shows by label is named by that label.
    const groupingLabelLookup = useMemo(
        () => groupingRequest && table ? gridForeignLabelLookup(table, schema, groupingRequest.groupBy.name) : null,
        [groupingRequest, table, schema],
    );
    const groupingQuery = useQuery({
        queryKey: editorKey('tableGrouping', groupingRequest?.query, groupingRequest ? { ...groupingRequest.variables, labelLookup: groupingLabelLookup } : null),
        queryFn: async ({ signal }) => {
            const data = await fetcher.query<Record<string, unknown>>(groupingRequest!.query, groupingRequest!.variables, { signal });
            if (!groupingLabelLookup || !table) return { data, labels: undefined };
            const buckets = data?.[`${table.name}Aggregate`];
            const keys = Array.isArray(buckets) ? buckets.map((bucket) => (bucket as Record<string, unknown>)[groupingRequest!.groupBy.graphQlName]) : [];
            // Labels are presentation: a lookup the server refuses leaves the keys showing.
            const labels = await fetchForeignLabels(fetcher, groupingLabelLookup, keys, signal).catch((reason) => {
                if (signal?.aborted) throw reason;
                return undefined;
            });
            return { data, labels };
        },
        enabled: groupingRequest !== null,
        // Do not carry old groups into a new table; a summary labelled with the
        // new schema but counted from the old one is worse than a short loading state.
        placeholderData: undefined,
    });

    const columns = useMemo(
        () => table ? getTableColumns(table, schema, onExpandContent, onOpenColumn) : [],
        [table, schema, onExpandContent, onOpenColumn]
    );

    // MODEL B drill-down: the response is keyed by the PARENT field and the child
    // page is nested under parent.data[0].<childField>. Unwrap it to the same
    // {data,total} shape a top-level paged result provides.
    const drill = useMemo(
        () => (id && (filterTable || filterColumn) && table)
            ? resolveDrillDown(table, schema, filterTable, filterColumn)
            : null,
        [id, filterTable, filterColumn, table, schema]
    );

    let rows: RowData[];
    let totalRows: number;
    // Flat-filter drills (simple FK) query the child table at the root, so their
    // response uses the standard `{ <table>: { data } }` shape — only MODEL B's
    // nested parent traversal needs unwrapping.
    if (drill && !canFlatFilterDrill(drill)) {
        const page = unwrapDrillDownPage(data, drill.parentTable.name, drill.childField);
        rows = page.data as RowData[];
        totalRows = page.total;
    } else {
        const tableData = data?.[table?.name ?? ''] as { data?: RowData[]; total?: number } | undefined;
        rows = tableData?.data ?? [];
        totalRows = tableData?.total ?? 0;
    }
    // NULL large binaries and JSON nulls, which the page read cannot tell apart.
    const probedRows = useNullProbe(table, rows);
    const pageCount = Math.max(1, Math.ceil(totalRows / pageSize));

    // Clamp the page index into range. The table-change reset above zeroes it on
    // a new table, but a shrinking row count (or a switch to a smaller table
    // whose data arrives after the reset) can still leave it past the last page
    // — e.g. "page 2 of 1", which also makes the offset query fetch an empty
    // window and strands the pager. Snap back to the last valid page (min 0),
    // while rendering so the out-of-range page is never committed.
    const clampedPageIndex = clampPageIndex(pageIndex, pageCount);
    if (clampedPageIndex !== pageIndex) setPageIndex(clampedPageIndex);

    const syncFiltersToUrl = useCallback((filters: ColumnFiltersState) => {
        // Start from the current query string so only 'cf' is rewritten —
        // building a fresh URLSearchParams dropped every other param (sort,
        // page, and any app-level params) on each filter change.
        const params = new URLSearchParams(search);
        const serialized = serializeColumnFilters(filters);
        if (serialized) params.set('cf', serialized);
        else params.delete('cf');
        const qs = params.toString();
        navigate(qs ? `?${qs}` : '?');
    }, [search, navigate]);

    // A new sort (here, or Back/Forward restoring one) starts at page 1.
    const [reconciledSort, setReconciledSort] = useState(sortParam);
    if (reconciledSort !== sortParam) {
        setReconciledSort(sortParam);
        if (pageIndex !== 0) setPageIndex(0);
    }

    const onSortingChange = useCallback((newSorting: SortingState) => {
        setPageIndex(0);
        if (scopedById) {
            setLocalSorting(newSorting);
            return;
        }
        const params = new URLSearchParams(search);
        const serialized = serializeGridSort(newSorting);
        if (serialized === serializeGridSort(configuredSort)) params.delete(GRID_SORT_PARAM);
        // Cleared while a configured sort exists: keep an empty value, or the
        // configured sort would come back.
        else params.set(GRID_SORT_PARAM, serialized);
        const qs = params.toString();
        navigate(qs ? `?${qs}` : '?');
    }, [scopedById, search, navigate, configuredSort]);

    const onColumnFiltersChange = useCallback((newFilters: ColumnFiltersState) => {
        setColumnFilters(newFilters);
        setPageIndex(0);
        if (!scopedById) syncFiltersToUrl(newFilters);
    }, [scopedById, syncFiltersToUrl]);

    // Removing the header quick search (its filter chip) rewrites only `filter`.
    const onClearQuickSearch = useCallback(() => {
        if (!readsQuickSearch) return;
        const params = new URLSearchParams(search);
        params.delete('filter');
        setPageIndex(0);
        const qs = params.toString();
        navigate(qs ? `?${qs}` : '?');
    }, [readsQuickSearch, search, navigate]);

    // "Clear all" drops the column filters and the quick search in ONE URL
    // write: two writes from the same `search` would each restore what the
    // other removed.
    const onClearAllFilters = useCallback(() => {
        setColumnFilters([]);
        setPageIndex(0);
        // A scoped grid's column filters are local; only the URL's quick
        // search may be its to remove.
        if (scopedById && !(readsQuickSearch && filterString)) return;
        const params = new URLSearchParams(search);
        if (!scopedById) params.delete('cf');
        params.delete('filter');
        const qs = params.toString();
        navigate(qs ? `?${qs}` : '?');
    }, [scopedById, readsQuickSearch, filterString, search, navigate]);

    const onPageIndexChange = useCallback((newPageIndex: number) => {
        setPageIndex(newPageIndex);
    }, []);

    // The server returns at most `_maxQueryRows` rows whatever limit is asked
    // for; a larger page size (a fitted tall window, a stale choice) would show
    // fewer rows than it claims and miscount the pages. Clamp it here, the one
    // way in, so the pager and the query agree with the server (G-08).
    const rowCeiling = schema.maxQueryRows;
    const onPageSizeChange = useCallback((newPageSize: number) => {
        setPageSize(rowCeiling !== undefined && rowCeiling > 0 ? Math.min(newPageSize, rowCeiling) : newPageSize);
        setPageSizeKnown(true);
        setPageIndex(0);
    }, [rowCeiling]);

    const onGroupingChange = useCallback((columnName: string | null) => {
        const params = withGroupingUrlParam(search, GRID_GROUP_BY_PARAM, columnName);
        // A configured measure is meaningful only while a grouping key is
        // selected; do not leave an inert `gs` to revive later through history.
        if (!columnName) params.delete(GRID_GROUP_SUM_PARAM);
        const qs = params.toString();
        navigate(qs ? `?${qs}` : '?');
    }, [search, navigate]);
    const onGroupingSumChange = useCallback((columnName: string | null) => {
        const params = withGroupingUrlParam(search, GRID_GROUP_SUM_PARAM, columnName);
        const qs = params.toString();
        navigate(qs ? `?${qs}` : '?');
    }, [search, navigate]);

    const primaryKeys = table?.primaryKeys ?? [];

    // Full-result-set export. Issues an EXPORT-projection variant of the grid
    // query — same filter/sort/drill context and variables, but selecting every
    // exportable column (long text included, binary excluded — see
    // exportableColumns) and no FK/multi-join blocks. The grid query must NOT be
    // reused here: it deliberately omits large-value columns, which would export
    // as silently blank cells.
    const exportQuery = useMemo(
        () => table
            ? buildQuery(table, schema, filterString, effectiveColumnFilters, id, filterTable, filterColumn, { fields: 'export' })
            : null,
        [table, schema, filterString, effectiveColumnFilters, id, filterTable, filterColumn]
    );

    const exportRows = useCallback<ExportRunner>(async (options) => {
        if (!exportQuery || !table) return null;
        const exportColumns = exportableColumns(table);
        const headers = exportHeaders(exportColumns, options.format);
        const fields = exportColumns.map((c) => c.name);
        return exportAllRows({
            headers,
            format: options.format,
            signal: options.signal,
            onProgress: options.onProgress,
            rowCap: options.rowCap,
            // Grid CSV targets Excel — emit the BOM so it opens as UTF-8.
            csv: { bom: true },
            fetchPage: async (offset, limit, signal) => {
                // Override only the paging window; every filter/sort variable
                // stays as the grid built it.
                const vars = { ...queryVariables, limit, offset };
                const pageData = await fetcher.query<QueryData>(exportQuery, vars, { signal });
                let pageRecords: RowData[];
                let total: number;
                if (drill && !canFlatFilterDrill(drill)) {
                    const page = unwrapDrillDownPage(pageData, drill.parentTable.name, drill.childField);
                    pageRecords = page.data as RowData[];
                    total = page.total;
                } else {
                    const td = pageData?.[table.name] as { data?: RowData[]; total?: number } | undefined;
                    pageRecords = td?.data ?? [];
                    total = td?.total ?? 0;
                }
                return { rows: pageRecords.map((r) => fields.map((f) => r[f])), total };
            },
        });
    }, [exportQuery, table, queryVariables, fetcher, drill]);

    // One object per real change, not per render: the grouped summary and the
    // grid read it, and a fresh object (and memberRequest closure) every render
    // re-rendered them on each keystroke elsewhere in the page.
    const groupingData = groupingQuery.data;
    const groupingLoading = groupingQuery.isLoading;
    const groupingError = groupingQuery.error as Error | null;
    const grouping = useMemo<UseDataTableResult['grouping']>(
        () => groupingRequest && table
            ? {
                column: groupingRequest.groupBy,
                sumColumn: groupingRequest.sumBy,
                ...readGroupingResult(groupingData?.data, table, groupingRequest, groupingData?.labels),
                loading: groupingLoading,
                error: groupingError,
                sort: groupingRequest.sort,
                onSortChange: setGroupingSort,
                memberRequest: (value) => buildGridGroupMemberRequest(table, groupingRequest.groupBy, value, effectiveColumnFilters, filterString, appliedSort),
            }
            : null,
        [groupingRequest, table, groupingData, groupingLoading, groupingError, effectiveColumnFilters, filterString, appliedSort],
    );

    return {
        columns,
        sorting,
        columnFilters,
        primaryKeys,
        pageIndex,
        pageSize,
        pageCount,
        rows: probedRows,
        totalRows,
        grouping,
        exportRows,
        // Waiting for the grid's size counts as loading: a read is coming.
        loading: isLoading || (readable && !pageSizeKnown),
        // In flight while previous rows are shown as placeholder (page turn,
        // sort, filter). Distinct from `loading`, which blanks the grid.
        // Reading the sort enum for a label sort is part of that refresh.
        fetching: (isFetching && !isLoading) || !labelSortSettled,
        // The filter failure takes precedence: it is why no query ran at all.
        error: filterError ?? (error as Error | null),
        onSortingChange,
        onColumnFiltersChange,
        onPageIndexChange,
        onPageSizeChange,
        onGroupingChange,
        onGroupingSumChange,
        onClearQuickSearch,
        onClearAllFilters,
    };
}
