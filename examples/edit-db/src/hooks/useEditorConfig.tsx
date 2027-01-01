import { createContext, useContext, type ReactNode } from 'react';
import type { TableAction } from '../lib/table-action';
import type { SqlDialectName } from '@bifrostql/react';

/** One configured grid sort: the column name and its direction (ascending unless `desc`). */
export interface DefaultSort {
    column: string;
    desc?: boolean;
}

/**
 * Optional, opt-in editor features. Kept tiny and separate from the data/schema
 * contexts so feature flags don't force those providers to re-render and so
 * TableList can read flags without prop-drilling through the router.
 */
/** One file for a host's saver: text as is, or binary bytes as base64 with `encoding: 'base64'`. */
export interface SaveFileRequest {
    filename: string;
    content: string;
    mime: string;
    encoding?: 'base64';
}

export interface EditorConfig {
    /**
     * Show per-table statistics (row-count bars, column/FK counts) in the table
     * list. Off by default: it issues a row-count query per table, which a host
     * may not want on every connect. Hosts opt in via `<Editor showStats />`.
     */
    showStats: boolean;
    /**
     * Restrict the editor to these tables, by GraphQL name or db name. Undefined
     * exposes everything the server returns — which on a managed host also means
     * its own bookkeeping tables (Azure SQL surfaces firewall rules this way).
     * Filtering here rather than in the sidebar keeps excluded tables out of
     * routing and FK lookups too, not just out of the list, and a shown table
     * gets no child column or link for them. It is not access control.
     */
    tables?: string[];
    /**
     * Columns visible by default per table, keyed by table name; every other
     * column starts hidden. Only the starting point — a viewer's own choices are
     * stored per table and win from then on.
     */
    defaultColumns?: Record<string, string[]>;
    /**
     * Columns to move to the right end of every grid, in this order. For audit
     * stamps (created/modified) that are read far less often than the data they
     * annotate but sit in the middle of the natural column order.
     */
    trailingColumns?: string[];
    /**
     * Sort a grid opens with, keyed by table name; `"*"` covers every table
     * without its own entry. Resolved by `resolveConfiguredSort` in
     * useDataTable, which drops an entry naming a column the table lacks or
     * cannot ORDER BY, so a host-wide `id desc` is safe on keyless tables.
     */
    defaultSort?: Record<string, DefaultSort>;
    /**
     * Column the header quick-search starts on, keyed by table name. Applied by
     * the header only when the column is one it can search (string/numeric);
     * anything else falls back to the first searchable column.
     */
    defaultSearchColumns?: Record<string, string>;
    /**
     * Host-contributed actions on each table in the navigation list, rendered in
     * the table's kebab menu AFTER the built-in Download actions. The host owns
     * what an action does; edit-db just invokes it with the schema table.
     */
    tableActions?: TableAction[];
    /**
     * Host-provided file saver. When present, every editor download (grid and
     * navigation exports) routes through it instead of the DOM anchor-download —
     * a desktop shell can show a native save dialog; the browser default stays
     * the anchor. Rejecting keeps the editor's own error reporting intact.
     * A binary download (the content viewer's Download) arrives with
     * `encoding: 'base64'` and its bytes base64-encoded in `content`.
     */
    saveFile?: (file: SaveFileRequest) => Promise<void>;
    /**
     * Render the editor's own "Skip to table data" link. On by default; a host
     * whose page chrome sits above the editor renders its skip link as the
     * page's first Tab stop instead and turns this one off.
     */
    skipLink?: boolean;
    /**
     * The connected engine, for "Copy as SQL INSERT" quoting
     * (`useRowCopyText`). Undefined writes standard SQL quoting.
     */
    sqlDialect?: SqlDialectName;
}

const defaultConfig: EditorConfig = { showStats: false };

const EditorConfigContext = createContext<EditorConfig>(defaultConfig);

export function EditorConfigProvider({ config, children }: { config: EditorConfig; children: ReactNode }) {
    return <EditorConfigContext.Provider value={config}>{children}</EditorConfigContext.Provider>;
}

export function useEditorConfig(): EditorConfig {
    return useContext(EditorConfigContext);
}
