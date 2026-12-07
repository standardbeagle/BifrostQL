/**
 * @module lib/drill-stack
 *
 * Pure-logic helpers for the stackable parent/child drill-down used by the
 * edit-db data panel. Each entry in the stack describes a side column: a
 * target table plus an optional filter (FK column + parent row id) that
 * scopes the child rows to those related to a row in the previous level.
 *
 * Kept free of React and the DOM so it can be unit-tested on its own.
 */

import { decodeRouteParts } from './row-id';

/**
 * A single frame in the drill navigation chain, visible as one side column.
 * `filterTable` + `filterId` + `filterColumn` describe the FK scoping applied
 * to `tableName`'s rows — they're optional so the same shape can also
 * represent a simple "open table X" panel.
 */
export interface DrillFrame {
    tableName: string;
    filterTable?: string;
    filterId?: string;
    filterColumn?: string;
    /**
     * The display label of the row `filterId` identifies, when its table has a
     * label of its own (row-label.ts), taken from the row the drill started on.
     * The breadcrumb shows it in place of `#key`. Display only: frame identity
     * ({@link framesEqual}) ignores it.
     */
    filterLabel?: string;
}

/**
 * Is `frame` the same drill target as `other` (same table + same filter)?
 *
 * Used for cycle detection — drilling the same (table, filterId, filterColumn)
 * we already have on the stack is a no-op. Using strict equality on all four
 * fields is safe because they are primitives.
 */
export function framesEqual(a: DrillFrame, b: DrillFrame): boolean {
    return a.tableName === b.tableName
        && a.filterTable === b.filterTable
        && a.filterId === b.filterId
        && a.filterColumn === b.filterColumn;
}

/**
 * Push `frame` onto `stack`, guarding against:
 *   1. Exact duplicates of the top frame (no-op, returns `stack`).
 *   2. Cycles — if `frame` already appears anywhere in the stack, truncate
 *      back to that frame instead of re-pushing. This produces the natural
 *      "breadcrumb jump" behaviour when a user drills back into an ancestor.
 *
 * Returns a new array; never mutates the input.
 */
export function pushDrillFrame(stack: DrillFrame[], frame: DrillFrame): DrillFrame[] {
    const top = stack[stack.length - 1];
    if (top && framesEqual(top, frame)) return stack;

    const existingIndex = stack.findIndex((f) => framesEqual(f, frame));
    if (existingIndex >= 0) {
        // Cycle / ancestor jump — truncate to (and including) the existing entry.
        return stack.slice(0, existingIndex + 1);
    }

    return [...stack, frame];
}

/**
 * Pop entries from `stack` down to (and including) `index`.
 * Popping index 0 yields an empty stack (all side columns closed); popping
 * an out-of-range index is a no-op.
 */
export function popDrillFramesTo(stack: DrillFrame[], index: number): DrillFrame[] {
    if (index < 0) return [];
    if (index >= stack.length) return stack;
    return stack.slice(0, index);
}

/**
 * What the crumb builder needs to know about a table: its label, and its key
 * columns so a composite row identity can show every column.
 */
export interface DrillTableInfo {
    label: string;
    primaryKeys?: string[];
    columns?: { name: string; label: string }[];
}

/**
 * A crumb displayed in the breadcrumb bar above the drill panels.
 * `index = -1` represents the main (non-stack) view.
 */
export interface DrillCrumb {
    /** -1 for the main view, 0+ for each side-column stack entry. */
    index: number;
    /** Display label — usually the table's human label. */
    label: string;
    /**
     * Optional secondary label: the row this level is scoped to, always paired
     * with the table that row belongs to. A child drill reads "from Customers
     * #42"; a drill that opens one row of its own table reads "#42".
     */
    detail?: string;
    /** The underlying frame for index >= 0 (undefined for main view). */
    frame?: DrillFrame;
}

/**
 * Display text for one row's identity, given the route-encoded id a drill frame
 * carries (`rowIdOf` / `encodeRouteParts`). A single-column key reads `#42`; a
 * composite key names every column, `#(Order 7, Line 2)`, so no key column is
 * dropped. An id that does not decode against the table's key count is shown as
 * it is rather than guessed at.
 */
export function rowIdentityText(routeId: string, table: DrillTableInfo | undefined): string {
    const keys = table?.primaryKeys ?? [];
    if (keys.length <= 1) return `#${decodeRouteParts(routeId, 1)[0]}`;
    let parts: string[];
    try {
        parts = decodeRouteParts(routeId, keys.length);
    } catch {
        return `#${routeId}`;
    }
    const labelOf = (key: string) => table?.columns?.find((c) => c.name === key)?.label ?? key;
    return `#(${keys.map((k, i) => `${labelOf(k)} ${parts[i]}`).join(', ')})`;
}

/**
 * Display text for the row a frame is scoped to: its label when the drill
 * carried one (`Ashgrove School`), else its key (`#8`, {@link rowIdentityText}).
 * Undefined for a frame scoped to no row.
 */
export function frameRowText(frame: DrillFrame | undefined, table: DrillTableInfo | undefined): string | undefined {
    if (!frame?.filterId) return undefined;
    return frame.filterLabel || rowIdentityText(frame.filterId, table);
}

/**
 * Whose row a frame's `filterId` identifies. A frame with a `filterTable` is a
 * child list scoped to one row of `filterTable`; a frame without one opens a row
 * of its own `tableName` (an FK or many-to-many drill). Never the previous
 * level's table: that pairing is what labelled an order level with a customer id
 * (#91).
 */
export function frameRowTable(frame: DrillFrame): string {
    return frame.filterTable ?? frame.tableName;
}

/**
 * The row selected at drill level `level` (-1 = main grid, 0+ = stack frames):
 * the parent row the next frame is scoped to, when that frame is a child list of
 * this level's table. An FK drill out of this level identifies a row of another
 * table, so it says nothing about which row of this level was picked.
 */
export function selectedRowAtLevel(mainTable: string, stack: DrillFrame[], level: number): string | undefined {
    const levelTable = level < 0 ? mainTable : stack[level]?.tableName;
    const next = stack[level + 1];
    if (!next || !next.filterId || !next.filterTable) return undefined;
    return next.filterTable === levelTable ? next.filterId : undefined;
}

/**
 * Resolve table labels for a drill stack and produce breadcrumb entries.
 *
 * @param mainTable - GraphQL name of the root/main table
 * @param stack     - Current drill stack
 * @param lookup    - Function returning a table's label and key columns for a GraphQL
 *                    table name, or `undefined` if not found (the raw name is shown).
 */
export function buildDrillCrumbs(
    mainTable: string,
    stack: DrillFrame[],
    lookup: (tableName: string) => DrillTableInfo | undefined,
): DrillCrumb[] {
    const labelFor = (name: string): string => lookup(name)?.label ?? name;

    const crumbs: DrillCrumb[] = [
        { index: -1, label: labelFor(mainTable) },
    ];

    for (let i = 0; i < stack.length; i++) {
        const frame = stack[i];
        let detail: string | undefined;
        if (frame.filterId) {
            const rowTable = frameRowTable(frame);
            const identity = frameRowText(frame, lookup(rowTable))!;
            detail = frame.filterTable ? `from ${labelFor(rowTable)} ${identity}` : identity;
        }
        crumbs.push({
            index: i,
            label: labelFor(frame.tableName),
            detail,
            frame,
        });
    }

    return crumbs;
}
