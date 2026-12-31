import { useState, useEffect, useLayoutEffect, useRef, type CSSProperties, type RefObject } from 'react'
import { TableList } from './table-list';
import { DataPanel } from './data-panel';
import { Route, Routes, usePath } from './lib/router';
import { Header } from './header';
import { DataEdit } from './data-edit';
import { ErrorBoundary } from './error-boundary';
import { ColumnNavProvider } from './hooks/useColumnNav';
import { usePanelSize } from './hooks/usePanelSize';
import { Button } from '@/components/ui/button';
import { PanelLeft, Database, Table2, MousePointerClick, Loader2 } from 'lucide-react';
import { useSchema } from './hooks/useSchema';
import { useEditorConfig } from './hooks/useEditorConfig';
import { useMediaQuery } from './hooks/useMediaQuery';
import { Alert, AlertDescription, AlertTitle } from '@/components/ui/alert';
import { AlertCircle } from 'lucide-react';

function StartPage() {
    const { loading, error, data } = useSchema();

    if (loading) {
        return (
            <div className="flex flex-col items-center justify-center h-full gap-3 text-muted-foreground">
                <Database className="size-10 animate-pulse" />
                <p className="text-sm">Loading schema...</p>
            </div>
        );
    }

    if (error) {
        return (
            <div role="alert" className="flex flex-col items-center justify-center h-full gap-4 max-w-md mx-auto text-center">
                <Database className="size-12 text-destructive" aria-hidden="true" />
                <div>
                    <h2 className="text-lg font-semibold text-foreground">Connection Error</h2>
                    <p className="mt-1 text-sm text-muted-foreground">{error.message}</p>
                </div>
            </div>
        );
    }

    if (data.length === 0) {
        return (
            <div className="flex flex-col items-center justify-center h-full gap-4 max-w-md mx-auto text-center">
                <Database className="size-12 text-muted-foreground/50" />
                <div>
                    <h2 className="text-lg font-semibold text-foreground">No Tables Found</h2>
                    <p className="mt-1 text-sm text-muted-foreground">
                        This database doesn't contain any tables. It may be a new or empty database.
                    </p>
                    <p className="mt-3 text-xs text-muted-foreground">
                        Create tables in your database and reconnect, or try a different connection.
                    </p>
                </div>
            </div>
        );
    }

    return (
        <div className="flex flex-col items-center justify-center h-full gap-6 max-w-lg mx-auto text-center">
            <div className="flex items-center gap-3" aria-hidden="true">
                <Table2 className="size-10 text-muted-foreground/50" />
                <MousePointerClick className="size-6 text-muted-foreground/50" />
            </div>
            <div>
                <h2 className="text-lg font-semibold text-foreground">Select a Table</h2>
                <p className="mt-1 text-sm text-muted-foreground">
                    Choose a table from the sidebar to browse and edit its data.
                </p>
            </div>
            <div className="text-xs text-muted-foreground border border-border rounded-md px-4 py-3 bg-muted/30">
                <p className="font-medium text-muted-foreground mb-1">{data.length} table{data.length !== 1 ? 's' : ''} available</p>
                <p className="leading-relaxed">
                    {data.slice(0, 8).map(t => t.label).join(', ')}
                    {data.length > 8 ? `, and ${data.length - 8} more` : ''}
                </p>
            </div>
        </div>
    );
}

// Gate that checks schema loading state before rendering children.
// Catches connection errors once here instead of showing duplicate
// error panels in Header, TableList, DataPanel, and DataEdit.
export function SchemaGate({ children }: { children: React.ReactNode }) {
    const { loading, error, retry } = useSchema();

    if (loading) {
        return (
            <div className="flex items-center justify-center flex-1 gap-3 bg-background text-foreground">
                <Loader2 className="size-6 animate-spin text-muted-foreground" />
                <span className="text-sm text-muted-foreground">Connecting to database...</span>
            </div>
        );
    }

    if (error) {
        return (
            <div className="flex items-center justify-center flex-1 bg-background text-foreground">
                <Alert variant="destructive" className="max-w-lg">
                    <AlertCircle className="size-4" />
                    <AlertTitle>Database Connection Error</AlertTitle>
                    <AlertDescription className="mt-2">
                        <p className="text-sm">{error.message}</p>
                        <p className="text-xs text-muted-foreground mt-2">
                            Check that the database server is running and reachable, then retry.
                        </p>
                        {retry && (
                            <Button type="button" variant="outline" size="sm" className="mt-3" onClick={retry}>
                                Retry
                            </Button>
                        )}
                    </AlertDescription>
                </Alert>
            </div>
        );
    }

    return <>{children}</>;
}

/**
 * The closed drawer stays in the grid, invisible. `hidden` (display: none)
 * once took the nav out of the grid, so <main> slid into the sidebar's column
 * and the data panel vanished whenever the sidebar was toggled closed.
 */
export function sidebarNavVisibility(open: boolean): string {
    return open ? 'visible' : 'invisible md:visible';
}

/**
 * The editor's grid tracks. At `md` and wider the table list is a resizable
 * column (there is no toggle there, so it is always shown). Below `md` there
 * is one column: the table list is a drawer laid over the grid in the same
 * cell ({@link SIDEBAR_DRAWER_CELL}, {@link MAIN_CELL}). Open, it used to be a
 * 240px column that left a 375px phone's grid 135px wide, its toolbar running
 * off the right edge (R1-14).
 */
export const SIDEBAR_GRID_COLUMNS = 'grid-cols-1 md:grid-cols-[var(--sidebar-width)_1fr]';
/** Below `md`: the drawer's place, over the grid, at most 85% of the width. */
export const SIDEBAR_DRAWER_CELL = 'max-md:col-start-1 max-md:row-start-2 max-md:z-40 max-md:w-[min(var(--sidebar-width),85%)] max-md:bg-background max-md:shadow-lg';
/** Below `md`: the grid's place, the whole width, under the drawer. */
export const MAIN_CELL = 'max-md:col-start-1 max-md:row-start-2';

/** Tailwind's `md`: at this width and wider the table list is a column, below it a drawer. */
export const SIDEBAR_COLUMN_QUERY = '(min-width: 768px)';

/** Below `md` a picked table closes the drawer, so the grid it opened is seen. */
export function isNarrowWindow(win: { matchMedia?: (q: string) => { matches: boolean } } | undefined = typeof window === 'undefined' ? undefined : window): boolean {
    return !!win?.matchMedia && !win.matchMedia(SIDEBAR_COLUMN_QUERY).matches;
}

/**
 * Below 480px of width or height (a phone, or 200% zoom of a laptop window)
 * the editor keeps a usable height and the host page scrolls to it, instead of
 * squeezing the grid to no rows under the wrapped header and toolbar
 * (WCAG 1.4.10). Wider and taller windows keep min-h-0 and fill their host.
 * The desktop shell scrolls its container at the same breakpoints (app.css).
 */
export const REFLOW_MIN_HEIGHT = 'min-h-0 max-[480px]:min-h-[24rem] [@media(max-height:480px)]:min-h-[24rem]';

/**
 * The sidebar starts closed below `md`, where it is an overlay with a toggle:
 * open, it took 240px of a 375px phone and left the grid a sliver.
 */
export function initialSidebarOpen(win: { matchMedia?: (q: string) => { matches: boolean } } | undefined = typeof window === 'undefined' ? undefined : window): boolean {
    return !win?.matchMedia || win.matchMedia(SIDEBAR_COLUMN_QUERY).matches;
}

/**
 * Whether the table-list drawer is open, and its setter. It closes when a
 * table is picked on a narrow window, and when the window narrows past `md`:
 * at `md` and wider the list is a column with no toggle, always shown, so the
 * open state carried over from there used to leave the drawer lying over the
 * grid once the window was narrowed. Both adjust while rendering, not in an
 * effect, so the grid never paints under an open drawer first.
 */
export function useSidebarDrawer(path: string): [boolean, (open: boolean) => void] {
    const [sidebarOpen, setSidebarOpen] = useState(() => initialSidebarOpen());
    const [drawerPath, setDrawerPath] = useState(path);
    if (path !== drawerPath) {
        setDrawerPath(path);
        if (isNarrowWindow()) setSidebarOpen(false);
    }
    const column = useMediaQuery(SIDEBAR_COLUMN_QUERY);
    const [wasColumn, setWasColumn] = useState(column);
    if (column !== wasColumn) {
        setWasColumn(column);
        if (!column) setSidebarOpen(false);
    }
    return [sidebarOpen, setSidebarOpen];
}

/**
 * When the drawer closes with focus inside it (a table picked there, or the
 * window narrowed past `md` with focus on a table link or the search box),
 * focus moves to the grid region. The closed drawer is `visibility: hidden`,
 * so the browser dropped focus to <body> and the next Tab started at the top
 * of the window (WCAG 2.4.3). A layout effect: it runs before the browser
 * restyles the hidden drawer, while focus is still on the element inside it.
 */
export function useDrawerFocusHandoff(open: boolean, navRef: RefObject<HTMLElement | null>, mainId = 'edit-db-main'): void {
    useLayoutEffect(() => {
        if (open || !isNarrowWindow()) return;
        const nav = navRef.current;
        const active = nav?.ownerDocument.activeElement;
        if (!nav || !active || !nav.contains(active)) return;
        nav.ownerDocument.getElementById(mainId)?.focus({ preventScroll: true });
    }, [open, navRef, mainId]);
}

function Layout() {
    const { skipLink = true } = useEditorConfig();
    const sidebar = usePanelSize({ key: 'sidebar-width', initial: 240, min: 150, max: 560, axis: 'x' });
    const path = usePath();
    const [sidebarOpen, setSidebarOpen] = useSidebarDrawer(path);
    const navRef = useRef<HTMLElement>(null);
    useDrawerFocusHandoff(sidebarOpen, navRef);

    return (
        <SchemaGate>
        <ColumnNavProvider>
            <div
                className={`grid h-full flex-1 bg-background text-foreground ${REFLOW_MIN_HEIGHT} grid-rows-[auto_1fr] ${SIDEBAR_GRID_COLUMNS}`}
                style={{ '--sidebar-width': `${sidebar.size}px` } as CSSProperties}
            >
                {/* Skip link (WCAG 2.4.1): the toolbar and the table list are ~30 Tab
                    stops before the grid. A click handler, not a #fragment, so the
                    host's router never sees the hash. UI-053. */}
                {skipLink && <a
                    href="#edit-db-main"
                    onClick={(e) => { e.preventDefault(); document.getElementById('edit-db-main')?.focus(); }}
                    className="sr-only focus:not-sr-only focus:absolute focus:top-1 focus:left-1 focus:z-[60] focus:rounded focus:bg-background focus:px-3 focus:py-1.5 focus:text-sm focus:ring-2 focus:ring-ring"
                >
                    Skip to table data
                </a>}
                <div className="col-span-full sticky top-0 z-50 bg-background border-b border-border flex items-center">
                    <Button
                        variant="ghost"
                        size="icon"
                        data-print="hide"
                        className="md:hidden ml-1 shrink-0"
                        onClick={() => setSidebarOpen(!sidebarOpen)}
                        aria-label="Toggle sidebar"
                        title="Toggle sidebar"
                    >
                        <PanelLeft className="size-5" />
                    </Button>
                    <div className="flex-1 min-w-0">
                        <ErrorBoundary section="Header">
                            <Routes>
                                <Route path='/:table/*' element={<Header />} />
                                <Route path='/:table' element={<Header />} />
                                <Route path='/' element={<Header />} />
                            </Routes>
                        </ErrorBoundary>
                    </div>
                </div>
                <nav aria-label="Tables" data-print="hide" ref={navRef} className={`relative border-r border-border overflow-hidden min-h-0 ${SIDEBAR_DRAWER_CELL} ${sidebarNavVisibility(sidebarOpen)}`}>
                    <ErrorBoundary section="Table List">
                        <TableList />
                    </ErrorBoundary>
                    <div
                        {...sidebar.separatorProps}
                        aria-label="Resize table list"
                        data-testid="sidebar-resize-handle"
                        className="absolute inset-y-0 right-0 w-1.5 cursor-col-resize select-none touch-none hover:bg-primary/40 focus-visible:bg-primary/60 focus-visible:outline-none"
                    />
                </nav>
                {/* tabIndex -1 + data-dialog-focus-fallback: where focus lands when a
                    dialog closes and the element that opened it is gone (ui/dialog.tsx). */}
                <main id="edit-db-main" tabIndex={-1} data-dialog-focus-fallback className={`flex flex-col overflow-hidden min-h-0 min-w-0 px-1 py-0.5 outline-none ${MAIN_CELL}`}>
                    <ErrorBoundary section="Data Panel">
                        <Routes>
                            <Route path='/:table/from/:filterTable/:id/edit/:editId' element={<DataPanel />} />
                            <Route path='/:table/from/:filterTable/:id' element={<DataPanel />} />
                            <Route path='/:table/:id/edit/:editId' element={<DataPanel />} />
                            <Route path='/:table/:id' element={<DataPanel />} />
                            <Route path='/:table/edit/:editId' element={<DataPanel />} />
                            {/* Bare create route: keeps the grid mounted behind the New-record
                                dialog and stops `:id` from capturing the "edit" keyword
                                (which fired a bogus get-by-id with $id="edit"). */}
                            <Route path='/:table/edit' element={<DataPanel />} />
                            <Route path='/:table' element={<DataPanel />} />
                            <Route path='/' element={<StartPage />} />
                            {/* Any other path (one no grid route takes) lands on the
                                start page rather than an empty pane (H-35). */}
                            <Route path='/*' element={<StartPage />} />
                        </Routes>
                    </ErrorBoundary>
                    <ErrorBoundary section="Data Edit">
                        <Routes>
                            <Route path='/:table/from/:filterTable/:id/edit/:editId' element={<DataEdit />} />
                            <Route path='/:table/:id/edit/:editId' element={<DataEdit />} />
                            <Route path='/:table/edit/:editId' element={<DataEdit />} />
                            <Route path='/:table/edit' element={<DataEdit />} />
                        </Routes>
                    </ErrorBoundary>
                </main>
            </div>
        </ColumnNavProvider>
        </SchemaGate>
    );
}

interface MainFrameProps {
    onLocate?: (location: string) => void;
}

export function MainFrame({ onLocate }: MainFrameProps) {
    const location = usePath();
    // Reported on a change of location only. A host's callback often gets a new identity on each
    // of its own navigations (react-router's `navigate`); reporting again then would push the
    // editor's old location over the host's Back.
    const report = useRef(onLocate);
    useLayoutEffect(() => { report.current = onLocate; });
    useEffect(() => { report.current?.(location); }, [location]);
    return <Layout/>;
}
