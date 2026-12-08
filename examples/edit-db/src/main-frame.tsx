import { useState, useEffect, type CSSProperties } from 'react'
import { TableList } from './table-list';
import { DataPanel } from './data-panel';
import { Route, Routes, usePath } from './hooks/usePath';
import { Header } from './header';
import { DataEdit } from './data-edit';
import { ErrorBoundary } from './error-boundary';
import { ColumnNavProvider } from './hooks/useColumnNav';
import { usePanelSize } from './hooks/usePanelSize';
import { Button } from '@/components/ui/button';
import { PanelLeft, Database, Table2, MousePointerClick, Loader2 } from 'lucide-react';
import { useSchema } from './hooks/useSchema';
import { useEditorConfig } from './hooks/useEditorConfig';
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
            <div className="flex items-center justify-center flex-1 gap-3 text-muted-foreground">
                <Loader2 className="size-6 animate-spin" />
                <span className="text-sm">Connecting to database...</span>
            </div>
        );
    }

    if (error) {
        return (
            <div className="flex items-center justify-center flex-1">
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
 * The closed sidebar keeps its (0px) grid cell. `hidden` (display: none)
 * took the nav out of the grid, so <main> slid into the 0px first column
 * and the data panel vanished whenever the sidebar was toggled closed.
 */
export function sidebarNavVisibility(open: boolean): string {
    return open ? 'visible' : 'invisible md:visible';
}

/**
 * The sidebar's grid track. The toggle exists only below `md`, so a sidebar
 * closed on a narrow window must come back at `md` and wider: a fixed 0px
 * track there left the table list unreachable (no toggle, and the resize
 * handle inside the 0px cell) until the window was narrowed again.
 */
export function sidebarGridColumns(open: boolean): string {
    return open
        ? 'grid-cols-[var(--sidebar-width)_1fr]'
        : 'grid-cols-[0px_1fr] md:grid-cols-[var(--sidebar-width)_1fr]';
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
    return !win?.matchMedia || win.matchMedia('(min-width: 768px)').matches;
}

function Layout() {
    const { skipLink = true } = useEditorConfig();
    const [sidebarOpen, setSidebarOpen] = useState(() => initialSidebarOpen());
    const sidebar = usePanelSize({ key: 'sidebar-width', initial: 240, min: 150, max: 560, axis: 'x' });

    return (
        <SchemaGate>
        <ColumnNavProvider>
            <div
                className={`grid h-full flex-1 ${REFLOW_MIN_HEIGHT} grid-rows-[auto_1fr] ${sidebarGridColumns(sidebarOpen)}`}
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
                        className="md:hidden ml-1 shrink-0"
                        onClick={() => setSidebarOpen(!sidebarOpen)}
                        aria-label="Toggle sidebar"
                        title="Toggle sidebar"
                    >
                        <PanelLeft className="size-5" />
                    </Button>
                    <div className="flex-1 min-w-0">
                        <ErrorBoundary section="Header">
                        data-print="hide"
                            <Routes>
                                <Route path='/:table/*' element={<Header />} />
                                <Route path='/:table' element={<Header />} />
                                <Route path='/' element={<Header />} />
                            </Routes>
                        </ErrorBoundary>
                    </div>
                </div>
                <nav aria-label="Tables" data-print="hide" className={`relative border-r border-border overflow-hidden min-h-0 ${sidebarNavVisibility(sidebarOpen)}`}>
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
                <main id="edit-db-main" tabIndex={-1} data-dialog-focus-fallback className="flex flex-col overflow-hidden min-h-0 px-1 py-0.5 outline-none">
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
    useEffect(() => { onLocate?.(location); }, [location, onLocate]);
    return <Layout/>;
}
