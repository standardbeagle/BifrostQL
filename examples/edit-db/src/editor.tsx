import { useMemo } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MainFrame } from './main-frame';
import { PathProvider } from './lib/router';
import { NavigationGuard } from './components/navigation-guard';
import { SchemaProvider } from './hooks/useSchema';
import { type GraphQLFetcher, EditorDataProvider } from './common/fetcher';
import { EditorConfigProvider, type DefaultSort, type SaveFileRequest } from './hooks/useEditorConfig';
import type { TableAction } from './lib/table-action';
import type { SqlDialectName } from '@bifrostql/react';
import { ToastProvider } from './hooks/useToast';
import { UnsavedEditsProvider } from './hooks/useUnsavedEdits';
import './globals.css';

/**
 * Props for the Editor component.
 * @interface EditorProps
 */
interface EditorProps {
    /** GraphQL endpoint URL. Either uri or fetcher is required. */
    uri?: string;
    /**
     * Initial internal editor route, read once on mount ('/' or '/<table>'). Not the host's mount prefix.
     * Defaults to '/'. Inside a host's @standardbeagle/virtual-router PathProvider the editor joins the
     * host's router, and uiPath applies only when the host is at the editor's root.
     */
    uiPath?: string;
    /** Custom GraphQL fetcher implementation for advanced use cases */
    fetcher?: GraphQLFetcher;
    /** Called with the editor's location (path, query and hash) whenever it changes */
    onLocate?: (location: string) => void;
    /**
     * Show per-table statistics (row-count bars, column/FK counts) in the table
     * list. Off by default — it issues a row-count query per table. Defaults to false.
     */
    showStats?: boolean;
    /**
     * Restrict the editor to these tables, by GraphQL name or db name. Omit to
     * expose every table the server returns, including any bookkeeping tables a
     * managed host adds to the database.
     */
    tables?: string[];
    /**
     * Columns visible by default per table, keyed by table name (`{ workshops:
     * ['id', 'number'] }`). Every other column of that table starts hidden.
     * A viewer's own column choices are stored per table and take over from there.
     */
    defaultColumns?: Record<string, string[]>;
    /** Columns to move to the right end of every grid, in this order (e.g. audit stamps). */
    trailingColumns?: string[];
    /**
     * Sort a grid opens with, keyed by table name; `"*"` applies to every table
     * without its own entry (`{ "*": { column: 'id', desc: true } }` opens every
     * list newest-first). A column the table lacks, or one that cannot be
     * ordered (blob/JSON), falls back to the editor's own default. Only the
     * starting point — the viewer's column-header clicks take over from there.
     */
    defaultSort?: Record<string, DefaultSort>;
    /**
     * Column the header quick-search starts on per table (`{ workshops:
     * 'number' }`) for tables people navigate by a business key rather than
     * the id. Ignored when that column is not searchable (string/numeric).
     */
    defaultSearchColumns?: Record<string, string>;
    /**
     * Actions the host adds to every table's kebab menu in the navigation list
     * (after the built-in Download actions). Each is invoked with the schema
     * table; what it does — open a query designer, copy DDL, … — is the host's.
     */
    tableActions?: TableAction[];
    /**
     * Host-provided file saver for every editor download (grid + navigation
     * exports). A desktop shell can route this to a native save dialog; omit it
     * and downloads use the browser anchor mechanism.
     */
    saveFile?: (file: SaveFileRequest) => Promise<void>;
    /**
     * Called with `true` when the editor starts holding staged (unsaved) grid
     * edits and `false` when they are saved, discarded or unmounted. A host
     * that unmounts or remounts the editor (disconnect, a transport or profile
     * switch) asks the user first while it last heard `true`; moves inside the
     * editor are guarded by the editor itself.
     */
    onUnsavedChange?: (dirty: boolean) => void;
    /**
     * Render the editor's "Skip to table data" link (WCAG 2.4.1). Defaults to
     * true. A host with its own header above the editor sets it false and puts
     * its own skip link first on the page, so the skip link is the first Tab
     * stop rather than one behind the host's controls.
     */
    skipLink?: boolean;
    /**
     * The connected database engine. A grid row's "Copy as SQL INSERT" quotes
     * its identifiers and values the way this engine reads them; omitted,
     * the INSERT uses standard SQL quoting (double-quoted identifiers).
     */
    sqlDialect?: SqlDialectName;
}

/**
 * Editor component - Root component for the database administration interface.
 * 
 * Sets up React Query, schema context, and client-side routing. Connects to
 * a GraphQL API (typically BifrostQL) to automatically generate forms and
 * data tables based on database schema introspection.
 * 
 * @example
 * ```tsx
 * <Editor uri="/graphql" uiPath="/" />
 * ```
 * 
 * @example
 * ```tsx
 * <Editor 
 *   fetcher={customFetcher} 
 *   uiPath="/orders"
 *   onLocate={(path) => console.log('Navigated to:', path)}
 * />
 * ```
 * 
 * @param props - Editor configuration props
 * @returns React element containing the full editor interface
 */
export function Editor({
    uri,
    fetcher,
    uiPath,
    onLocate,
    showStats = false,
    tables,
    defaultColumns,
    trailingColumns,
    defaultSort,
    defaultSearchColumns,
    tableActions,
    saveFile,
    onUnsavedChange,
    skipLink = true,
    sqlDialect,
}: EditorProps) {
    // Memoized: the config context feeds the schema filter and every grid, so a
    // fresh object each render would re-run those consumers for nothing.
    const config = useMemo(
        () => ({ showStats, tables, defaultColumns, trailingColumns, defaultSort, defaultSearchColumns, tableActions, saveFile, skipLink, sqlDialect }),
        [showStats, tables, defaultColumns, trailingColumns, defaultSort, defaultSearchColumns, tableActions, saveFile, skipLink, sqlDialect],
    );

    const queryClient = useMemo(() => new QueryClient({
        defaultOptions: {
            queries: {
                staleTime: 5 * 60 * 1000,
                retry: 1,
            },
        },
    }), []);

    if (!fetcher && !uri) {
        throw new Error(
            'Editor requires either a `fetcher` (GraphQLFetcher) or a `uri` prop to reach the GraphQL endpoint; neither was provided.',
        );
    }

    return (
        <QueryClientProvider client={queryClient}>
            <EditorDataProvider {...(fetcher ? { fetcher } : { uri: uri as string })}>
                <EditorConfigProvider config={config}>
                    <ToastProvider>
                        <UnsavedEditsProvider onChange={onUnsavedChange}>
                            {/* Inside a host's PathProvider the editor joins the host's router (one history, and
                                the host's navigations ask before staged edits are lost); on its own it keeps its
                                own, starting at uiPath. */}
                            <PathProvider path={uiPath || "/"} join>
                                <SchemaProvider>
                                    <MainFrame onLocate={onLocate} />
                                </SchemaProvider>
                                <NavigationGuard />
                            </PathProvider>
                        </UnsavedEditsProvider>
                    </ToastProvider>
                </EditorConfigProvider>
            </EditorDataProvider>
        </QueryClientProvider>
    )
}
