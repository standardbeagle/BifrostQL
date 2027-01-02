import { useState, useCallback, useEffect, useMemo, useRef } from 'react';
import { PathProvider } from '@standardbeagle/virtual-router';
import Editor, { serializeColumnFilters, type SavedObject, type SaveFileRequest, type TableAction, type Table as EditDbTable } from '@standardbeagle/edit-db';
import '@standardbeagle/edit-db/style.css';
import {
  WelcomePanel,
  ConnectionForm,
  ProviderSelect,
  QuickStart,
  Provider,
} from './connection';
import { AboutPanel } from './about/AboutPanel';
import { loadSession } from './connection/session';
import { SqlConsole } from './SqlConsole';
import { QueryBuilderWorkspace } from './designer/QueryBuilderWorkspace';
import { FormBuilderPane } from './forms/FormBuilderPane';
import { ReportsPane } from './reports/ReportsPane';
import { ErdPane } from './erd/ErdPane';
import { ChartPane } from './charts/ChartPane';
import type { ChartDefinition, ChartDrillFilter } from './charts/chart-model';
import { PivotPane } from './pivot/PivotPane';
import type { PivotDefinition } from './pivot/pivot-model';
import { DashboardPane } from './dashboards/DashboardPane';
import './erd/erd.css';
import { runFormsMigrationOnce } from './forms/forms-migration-boot';
import { isSqlBridgeAvailable, probeSqlBridge } from './lib/sql-bridge';
import { getTableDdl, isNativeSaveAvailable, saveBinaryFileNative, saveTextFileNative } from './lib/file-bridge';
import { qualifiedDbName } from './lib/table-identity';
import {
  fetchProfiles,
  resolveActiveProfile,
  saveActiveProfileId,
  DEFAULT_PROFILES,
} from './profiles/api-profiles';
import type { ApiProfile } from './profiles/types';
import { EditorHeader, SkipToContent, paneMainId, type EditorPane } from './EditorHeader';
import { PaneDeck } from './PaneDeck';
import { EDITOR_PANES } from './lib/editor-panes';
import { focusScreen } from './lib/focus-screen';
import { installFocusRescue } from './lib/focus-rescue';
import { documentTitle } from './lib/document-title';
import { useTableLabels } from './hooks/useTableLabels';
import { useDialogs } from './lib/dialogs';
import { createUnsavedWorkStore, describeUnsavedWork, UnsavedWorkProvider, useReportUnsavedWork } from './lib/unsaved-work';
import { useHealthCheck } from './hooks/useHealthCheck';
import { installNavigationGuard } from './lib/navigation-guard';
import { useTransport } from './hooks/useTransport';
import { useConnectionFlows } from './hooks/useConnectionFlows';
import { useResolvedTheme } from './hooks/useTheme';
import { ThemeSwitch } from './ThemeSwitch';
import { ShellNotice } from './ShellNotice';
import { DbaPane } from './dba/DbaPane';
import { GlobalSearch } from './search/GlobalSearch';
import { GlobalSearchContext } from './search/search-context';
import { MetadataPane } from './metadata/MetadataPane';
import { AssistantPane } from './assistant/AssistantPane';
import type { DbaNavigation, DbaTableFocus } from './dba/dba-navigation';
import { useSchemaReloaded, useSchemaScopedFetcher } from './lib/schema-reload';
import './lib/pdf-worker';
import './connection/connection.css';
import './app.css';

type AppView = 'welcome' | 'quickstart' | 'provider-select' | 'connect' | 'editor' | 'about';

/** Reports the embedded editor's staged grid edits into the shell's unsaved-work seam. */
function GridEditsReport({ dirty }: { dirty: boolean }) {
  useReportUnsavedWork(GRID_EDITS_LABEL, dirty);
  return null;
}
const GRID_EDITS_LABEL = 'staged grid edits';

function addressPath(): string {
  const { pathname, search } = window.location;
  return `${pathname || '/'}${search}`;
}

/**
 * Whether going from one editor route to another drops unsaved edits: the grid's
 * staged cells last as long as its table, a record form as long as its route.
 */
function leavesEdits(from: string, to: string): boolean {
  const [fromPath, toPath] = [from, to].map((path) => path.split(/[?#]/)[0]);
  if (fromPath === toPath) return false;
  return fromPath.split('/')[1] !== toPath.split('/')[1] || isRecordRoute(fromPath);
}

function isRecordRoute(path: string): boolean {
  return /\/edit(\/|$)/.test(path.split(/[?#]/)[0]);
}

export default function App() {
  // Lazy initializer, not a render-body call: loadSession() parses, sanitizes
  // and WRITES BACK to sessionStorage, and returns a fresh object each time.
  // Running that on every render repeated the write cycle for nothing and
  // handed useConnectionFlows a new `restored` identity, when the value is
  // only ever meaningful on mount.
  const [restored] = useState(loadSession);
  // Subscribing keeps the theme's OS listener live on every screen, so System
  // follows a light/dark change on the welcome screen too, not only once the
  // header's switch is mounted.
  useResolvedTheme();
  const [currentView, setCurrentView] = useState<AppView>(restored ? 'editor' : 'welcome');
  // View to return to when leaving the About page (opened from welcome or editor).
  const [aboutReturnView, setAboutReturnView] = useState<AppView>('welcome');
  const [editorKey, setEditorKey] = useState(0);

  // UI-051: leaving the editor unmounts every pane, so the work they report
  // unsaved (SQL text, a builder design, staged grid edits) is asked about
  // first. Nothing unsaved means no dialog: Disconnect stays one click.
  const [unsavedWork] = useState(createUnsavedWorkStore);
  const { confirm, dialogs } = useDialogs();
  // edit-db's Editor says when it holds staged grid edits (onUnsavedChange).
  // A transport toggle, a profile switch or a drill from a chart remounts the
  // Editor alone, which drops exactly those edits, so those moves ask about
  // them (and only them) first. The ref is read at click time, and a move
  // with nothing staged runs synchronously, exactly as it did before.
  const [gridEditsDirty, setGridEditsDirty] = useState(false);
  const gridEditsDirtyRef = useRef(false);
  const handleEditorUnsavedChange = useCallback((dirty: boolean) => {
    gridEditsDirtyRef.current = dirty;
    setGridEditsDirty(dirty);
  }, []);
  const guardEditorRemount = useCallback((confirmLabel: string, move: () => void): void => {
    if (!gridEditsDirtyRef.current) { move(); return; }
    void confirm({ title: 'Discard unsaved work?', description: describeUnsavedWork([GRID_EDITS_LABEL]), confirmLabel, destructive: true })
      .then((discard) => { if (discard) move(); });
  }, [confirm]);
  // Editor pane toggle: GraphQL editor (default) vs raw SQL console. The SQL
  // console rides the Photino bridge, so it's only offered inside the desktop app.
  const [editorPane, setEditorPane] = useState<EditorPane>('graphql');
  const [chartToOpen, setChartToOpen] = useState<{ definition: ChartDefinition; title?: string } | null>(null);
  const [pivotToOpen, setPivotToOpen] = useState<{ definition: PivotDefinition; title?: string } | null>(null);
  const [dashboardToOpen, setDashboardToOpen] = useState<string | null>(null);
  // "Edit as query": the table the builder pane should seed a fresh design from.
  // One-shot, cleared by the pane once consumed (same replay rationale as
  // savedQueryToOpen below).
  const [builderSeedTable, setBuilderSeedTable] = useState<string | null>(null);
  // "Open in ERD": one-shot focus request for the diagram pane.
  const [erdFocusTable, setErdFocusTable] = useState<string | null>(null);
  // A table the Data pane's menu asked the Performance pane's data tools to show.
  const [dbaFocus, setDbaFocus] = useState<DbaTableFocus | null>(null);
  // The whole-database search dialog: open, and the text it opens with (Find column presets one).
  const [search, setSearch] = useState<{ open: boolean; query: string }>({ open: false, query: '' });
  const openSearch = useCallback((query = '') => setSearch({ open: true, query }), []);
  const closeSearch = useCallback(() => setSearch((s) => ({ ...s, open: false })), []);
  // Transient shell notice (bottom-right, auto-dismissing): feedback for shell
  // actions that have no pane of their own — Copy DDL, native saves.
  const [shellNotice, setShellNotice] = useState<string | null>(null);
  const noticeTimer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const notify = useCallback((message: string) => {
    setShellNotice(message);
    if (noticeTimer.current) clearTimeout(noticeTimer.current);
    noticeTimer.current = setTimeout(() => setShellNotice(null), 4000);
  }, []);
  useEffect(() => () => { if (noticeTimer.current) clearTimeout(noticeTimer.current); }, []);
  // Desktop-shell hardening: the Photino window places no restriction on
  // top-frame navigation (and Photino 4.x exposes no navigation event to hook
  // host-side), so the page itself cancels any anchor-driven top-frame
  // navigation away from the local origin the shell was served from.
  useEffect(() => installNavigationGuard(), []);
  // The native bridge answers synchronously, but the opt-in HTTP transport has to
  // be probed, so this starts at the synchronous answer and upgrades if the probe
  // finds one. Without the probe the desktop-only panes would stay hidden in a
  // headless host even when the bridge is reachable.
  const [sqlBridgeAvailable, setSqlBridgeAvailable] = useState(isSqlBridgeAvailable());
  useEffect(() => {
    let cancelled = false;
    void probeSqlBridge().then((available) => {
      if (!cancelled) setSqlBridgeAvailable(available);
    });
    return () => { cancelled = true; };
  }, []);
  // Ctrl+K (Cmd+K) anywhere in the editor opens the whole-database search. It rides the
  // desktop bridge like the Performance pane, so a browser-only host has no shortcut.
  const searchAvailable = currentView === 'editor' && sqlBridgeAvailable;
  useEffect(() => {
    if (!searchAvailable) return undefined;
    const onKeyDown = (event: KeyboardEvent) => {
      if ((event.ctrlKey || event.metaKey) && !event.shiftKey && !event.altKey && event.key.toLowerCase() === 'k') {
        event.preventDefault();
        openSearch();
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [searchAvailable, openSearch]);

  // Saved queries (builder pane). The nav rail lists them and asks the designer
  // to open one; the designer owns save/rename/delete and tells the rail when the
  // store changed. A fresh object per click so reopening the same query re-loads
  // it (after confirming any unsaved edits) rather than being a no-op.
  //
  // The request is one-shot: the designer clears it once consumed. The builder
  // pane is conditionally rendered, so a pane switch unmounts and remounts it —
  // a request left standing would be replayed on remount and resurrect a query
  // the user had since deleted, with its old id and version.
  const [savedQueryToOpen, setSavedQueryToOpen] = useState<SavedObject | null>(null);
  const [activeSavedQueryId, setActiveSavedQueryId] = useState<string | null>(null);
  const [savedQueryListToken, setSavedQueryListToken] = useState(0);
  const handleOpenSavedQuery = useCallback((query: SavedObject) => {
    setSavedQueryToOpen({ ...query });
  }, []);
  const handleSavedQueryOpenHandled = useCallback(() => {
    setSavedQueryToOpen(null);
  }, []);
  const handleSavedQueryStoreChanged = useCallback(() => {
    setSavedQueryListToken((t) => t + 1);
  }, []);

  // API profiles (slice 6a endpoint). The picker re-points the embedded editor
  // at `?profile=<serverProfile>` so the server serves that profile's schema.
  const [apiProfiles, setApiProfiles] = useState<ApiProfile[]>(DEFAULT_PROFILES);
  // Non-null when the list above is the raw fallback because the endpoint
  // could not be read, so the picker can distinguish that from a connection
  // that genuinely exposes one profile.
  const [profilesUnavailable, setProfilesUnavailable] = useState<string | null>(null);
  const [activeProfileId, setActiveProfileId] = useState<string>(
    () => resolveActiveProfile(DEFAULT_PROFILES).id,
  );

  // Transition into the editor view. Bumping the key remounts the editor so it
  // re-introspects the freshly connected schema.
  // The first entry (a restored session, or the startup connection) opens on
  // the address bar's route; a later connect is a new database, where the
  // previous one's table route would read "Table not found".
  const editorEnteredRef = useRef(Boolean(restored));
  const enterEditor = useCallback(() => {
    if (editorEnteredRef.current) {
      window.history.pushState(null, '', '/');
      setEditorPath('/');
    }
    editorEnteredRef.current = true;
    setEditorKey((k) => k + 1);
    setCurrentView('editor');
  }, []);

  // The editor's route. The shell is its host router: the editor joins the
  // PathProvider around it, so a move inside it is one history entry
  // (`handleEditorLocation`) and a move from outside (Back, Forward, a diagram
  // node) is a new `editorPath`, which the editor follows without remounting.
  // The token remounts it for a move that needs a fresh one.
  //
  // Seeded from the address bar, not '/': the window opens on whatever URL the
  // user (or a link) asked for, so a reload or a deep link to `/<table>` must
  // land there rather than on the start page. The server falls back to
  // index.html for every unknown path, so any route reaches this.
  const [editorPath, setEditorPath] = useState(addressPath);
  const [editorRouteToken, setEditorRouteToken] = useState(0);
  const handleEditorLocation = useCallback((location: string) => {
    window.history.pushState(null, '', location);
    setEditorPath(location);
  }, []);

  useEffect(() => {
    const onPopState = () => {
      const to = addressPath();
      if (to === editorPath) return;
      const follow = () => {
        setEditorPane('graphql');
        setEditorPath(to);
      };
      if (!gridEditsDirtyRef.current || !leavesEdits(editorPath, to)) { follow(); return; }
      const label = isRecordRoute(editorPath) ? 'the open record form' : GRID_EDITS_LABEL;
      void confirm({ title: 'Discard unsaved work?', description: describeUnsavedWork([label]), confirmLabel: 'Discard and leave', destructive: true })
        .then((discard) => {
          if (discard) follow();
          // The browser has already moved: put the address back.
          else window.history.pushState(null, '', editorPath);
        });
    };
    window.addEventListener('popstate', onPopState);
    return () => window.removeEventListener('popstate', onPopState);
  }, [editorPath, confirm]);

  // The editor reads the schema once per mount. After a schema reload (DDL in
  // the SQL pane, the Metadata pane's reload) it would keep showing the old
  // tables and columns, so it remounts on the route the user is on.
  useSchemaReloaded(useCallback(() => guardEditorRemount('Discard and reload', () => {
    setEditorRouteToken((token) => token + 1);
  }), [guardEditorRemount]));

  const handleOpenTableView = useCallback((tableName: string, filters?: ChartDrillFilter[]) => guardEditorRemount('Discard and open table', () => {
    setEditorPane('graphql');
    // The `cf` query param is the grid's source of truth for column filters
    // (useDataTable reconciles from it), so a chart drill-through and a
    // hand-typed URL land on the identical filtered grid.
    const cf = filters?.length
      ? `?cf=${encodeURIComponent(serializeColumnFilters(filters.map((f) => ({ id: f.column, value: { operator: f.operator, value: f.value } }))))}`
      : '';
    const path = `/${encodeURIComponent(tableName)}${cf}`;
    // Keep the address bar honest for the user; the editor follows editorPath.
    window.history.pushState(null, '', path);
    setEditorPath(path);
    // Bump unconditionally: re-opening the same table must re-seed the route
    // even when the path string is unchanged.
    setEditorRouteToken((token) => token + 1);
  }), [guardEditorRemount]);
  const handleOpenDiagramTable = useCallback((tableName: string) => handleOpenTableView(tableName), [handleOpenTableView]);
  // The Performance pane's jumps out: a table (filtered) in the Data pane, or the ER diagram on it.
  const dbaNavigation = useMemo(() => ({
    openTable: (graphQlTable: string, filters?: ChartDrillFilter[]) => handleOpenTableView(graphQlTable, filters),
    openDiagram: (graphQlTable: string) => {
      setErdFocusTable(graphQlTable);
      setEditorPane('erd');
    },
  }), [handleOpenTableView]);

  // The search's jumps: the Performance pane's, plus View diff in that pane.
  const searchNavigation = useMemo<DbaNavigation>(() => ({
    ...dbaNavigation,
    focusTable: (focus) => {
      setDbaFocus((current) => ({ ...focus, nonce: (current?.nonce ?? 0) + 1 }));
      setEditorPane('dba');
    },
  }), [dbaNavigation]);

  // The shell's contribution to edit-db's navigation kebab: "Edit as query"
  // opens the visual query builder seeded with the table. The builder rides the
  // Photino bridge (shared probe with the SQL console), so browser-only hosts
  // never see the action at all — absent, not disabled.
  const editorTableActions = useMemo<TableAction[]>(() => {
    const actions: TableAction[] = [{
      // ERD nodes key on the GraphQL table name; the diagram works in any host.
      id: 'open-in-erd',
      label: 'Open in ERD',
      onSelect: (table: EditDbTable) => {
        setErdFocusTable(table.name);
        setEditorPane('erd');
      },
    }];
    if (sqlBridgeAvailable) {
      actions.push({
        id: 'edit-as-query',
        label: 'Edit as query',
        onSelect: (table: EditDbTable) => {
          // edit-db's dbName is the BARE name and repeats across schemas; the
          // GraphQL name is unique, and the builder schema carries it.
          setBuilderSeedTable(table.graphQlName);
          setEditorPane('builder');
        },
      });
      actions.push({
        id: 'view-diff',
        label: 'Raw vs API view',
        onSelect: (table: EditDbTable) => {
          if (!table.schema) return;
          setDbaFocus((current) => ({ tab: 'viewdiff', schema: table.schema!, table: table.dbName, nonce: (current?.nonce ?? 0) + 1 }));
          setEditorPane('dba');
        },
      });
      actions.push({
        id: 'copy-ddl',
        label: 'Copy DDL',
        onSelect: async (table: EditDbTable) => {
          try {
            const result = await getTableDdl(qualifiedDbName(table));
            await navigator.clipboard.writeText(result.ddl);
            notify(`CREATE TABLE for ${result.table} copied to the clipboard`);
          } catch (e: unknown) {
            notify(`Copy DDL failed: ${(e as Error).message}`);
          }
        },
      });
    }
    return actions;
  }, [sqlBridgeAvailable, notify]);

  // Native saves: when the in-process Photino bridge is up, every editor
  // download routes through the OS save dialog instead of the anchor fallback.
  // A cancelled dialog is a quiet non-event; a chosen path gets a notice.
  const editorSaveFile = useMemo(() => {
    if (!isNativeSaveAvailable()) return undefined;
    return async (file: SaveFileRequest) => {
      const result = file.encoding === 'base64'
        ? await saveBinaryFileNative(file.filename, file.content)
        : await saveTextFileNative(file.filename, file.content);
      if (result.saved && result.path) notify(`Saved ${result.path}`);
    };
  }, [notify]);

  // Grid toolbar sends a shell event so edit-db stays transport-agnostic. Its
  // table identity is schema-derived; filter decoding stays in edit-db and is
  // intentionally not reconstructed from page rows here.
  useEffect(() => {
    const visualize = (event: Event) => {
      const detail = (event as CustomEvent<{ table?: string; filter?: Record<string, unknown>; filterType?: string }>).detail;
      const table = detail?.table;
      if (!table) return;
      setChartToOpen({ definition: { kind: 'bifrost.chart', version: 1, source: { kind: 'table', table, filter: detail.filter, filterType: detail.filter ? detail.filterType : undefined }, dimensions: [], measures: [{ op: 'count' }], chartType: 'bar', limit: 100 } });
      setEditorPane('charts');
    };
    window.addEventListener('bifrostql:visualize', visualize);
    return () => window.removeEventListener('bifrostql:visualize', visualize);
  }, []);

  // First-run migration: once the app reaches the editor (i.e. is connected to a
  // server that can serve /_saved-objects), lift any legacy localStorage forms into
  // the saved-object store. Fire-and-forget and idempotent; runs at most once per
  // session and is a no-op after it has succeeded once.
  const migrationRan = useRef(false);
  useEffect(() => {
    if (currentView === 'editor' && !migrationRan.current) {
      migrationRan.current = true;
      void runFormsMigrationOnce();
    }
  }, [currentView]);

  const leaveEditorAfterFailedRestore = useCallback(() => setCurrentView('welcome'), []);
  const flows = useConnectionFlows({ restored, enterEditor, onRestoreFailed: leaveEditorAfterFailedRestore });
  const {
    setConnectionState,
    errorMessage,
    setErrorMessage,
    retryVaultServer,
    connectionInfo,
    recentConnections,
    vaultServers,
    selectedProvider,
    setSelectedProvider,
    isLaunching,
    launchProgress,
    handleTestConnection,
    handleConnect,
    handleConnectVaultServer,
    handleSelectRecentConnection,
    handleQuickStartLaunch,
    handleRemoveRecentConnection,
    handleClearRecentConnections,
    handleDisconnect,
  } = flows;

  // The health check runs outside the render flow, so it reads the live view
  // through a ref rather than closing over a stale `currentView`.
  const currentViewRef = useRef(currentView);
  // Committed in an effect rather than assigned during render: a render can be
  // discarded or replayed under concurrent rendering, and mutating a ref on the
  // way through is a side effect on state nobody rolls back.
  useEffect(() => {
    currentViewRef.current = currentView;
  }, [currentView]);

  // The server lost its database binding (restart). Nothing the client holds can
  // restore it — the session in sessionStorage only records *which* database was
  // open, and credentials never cross HTTP — so send the user back to the
  // connect flow instead of leaving the editor stuck on "Connecting…".
  const handleServerUnbound = useCallback(() => {
    if (currentViewRef.current !== 'editor') return;
    handleDisconnect();
    setCurrentView('welcome');
    setErrorMessage('The server restarted and no longer has a database connection. Please reconnect.');
  }, [handleDisconnect, setErrorMessage]);

  // Periodic health check — detects backend restarts and auto-recovers.
  useHealthCheck(setErrorMessage, setConnectionState, handleServerUnbound);

  // Refresh the profile list whenever the active connection changes. The
  // server schema is connection-scoped, so each connection may expose a
  // different set of module profiles. On failure fetchProfiles() falls back to
  // DEFAULT_PROFILES (single raw entry → picker disabled).
  const connectionKey = connectionInfo?.id ?? null;
  // The persisted profile id cannot be resolved against the real list until it
  // arrives, so the editor must not mount before then: it caches the schema it
  // introspects on mount forever (per-mount QueryClient, staleTime Infinity),
  // and a mount on the raw default would pin profile A's schema over profile
  // B's data for the rest of the session.
  const [profilesResolved, setProfilesResolved] = useState(false);
  // Bumped when the Metadata pane applies a profile: the list may have gained one.
  const [profilesToken, setProfilesToken] = useState(0);
  useEffect(() => {
    let cancelled = false;
    fetchProfiles().then((result) => {
      if (cancelled) return;
      const fetched = result.profiles;
      setApiProfiles(fetched);
      setProfilesUnavailable(result.status === 'unavailable' ? result.reason : null);
      setActiveProfileId(resolveActiveProfile(fetched).id);
      setProfilesResolved(true);
    });
    return () => { cancelled = true; };
  }, [connectionKey, profilesToken]);

  const handleSelectProfile = useCallback((id: string) => guardEditorRemount('Discard and switch profile', () => {
    saveActiveProfileId(id);
    setActiveProfileId(id);
  }), [guardEditorRemount]);

  // The Metadata pane applied a profile: the server rebuilt its models, so the picker re-reads
  // the list, selects that profile, and the Data editor remounts on it (its schema is cached per
  // mount). The route token remounts the editor alone, as a profile switch does.
  const handleProfileApplied = useCallback((name: string) => {
    setProfilesToken((token) => token + 1);
    guardEditorRemount('Discard and use the profile', () => {
      saveActiveProfileId(name);
      setActiveProfileId(name);
      setEditorRouteToken((token) => token + 1);
    });
  }, [guardEditorRemount]);

  const activeProfile = apiProfiles.find((p) => p.id === activeProfileId) ?? apiProfiles[0];
  // The server serves each module profile's schema behind a `?profile=` query
  // param. We thread that onto both the HTTP GraphQL path and the binary
  // WebSocket path so the selected transport hits the right profile-scoped
  // endpoint.
  const serverProfile = activeProfile.serverProfile;
  const graphqlPath = serverProfile
    ? `/graphql?profile=${encodeURIComponent(serverProfile)}`
    : '/graphql';
  const binaryPath = serverProfile
    ? `/bifrost-ws?profile=${encodeURIComponent(serverProfile)}`
    : '/bifrost-ws';

  const { transportMode, toggleTransport, transportConnected, editorFetcher } =
    useTransport(graphqlPath, binaryPath);
  // Every pane but the Data editor reads the schema through this fetcher, in an effect keyed on
  // it: a new one after each schema reload re-reads it in every mounted pane (Charts, Pivot, ER
  // diagram, Reports, Dashboards, Assistant, Form builder) without remounting them, so their
  // drafts stay. The editor remounts instead (below), behind the unsaved-edits guard.
  const paneFetcher = useSchemaScopedFetcher(editorFetcher);
  // The Assistant's way out to the panes its cards came from.
  // Each opens under the card's own title, or on the dashboard the card saved (H-48, H-50).
  const handleOpenChart = useCallback((definition: ChartDefinition, title?: string) => {
    setChartToOpen({ definition, title });
    setEditorPane('charts');
  }, []);
  const handleOpenPivot = useCallback((definition: PivotDefinition, title?: string) => {
    setPivotToOpen({ definition, title });
    setEditorPane('pivot');
  }, []);
  const handleOpenDashboards = useCallback((dashboardId?: string) => {
    setDashboardToOpen(dashboardId ?? null);
    setEditorPane('dashboards');
  }, []);
  const handleOpenMetadata = useCallback(() => setEditorPane('metadata'), []);
  const handleToggleTransport = useCallback(
    () => guardEditorRemount('Discard and switch transport', toggleTransport),
    [guardEditorRemount, toggleTransport],
  );

  const handleTryItNow = useCallback(() => {
    setCurrentView('quickstart');
  }, []);

  const handleProviderSelect = useCallback((provider: Provider) => {
    setSelectedProvider(provider);
    setCurrentView('connect');
  }, [setSelectedProvider]);

  const confirmLeaveEditor = useCallback(async (confirmLabel: string): Promise<boolean> => {
    const pending = unsavedWork.pending();
    if (pending.length === 0) return true;
    return confirm({ title: 'Discard unsaved work?', description: describeUnsavedWork(pending), confirmLabel, destructive: true });
  }, [unsavedWork, confirm]);

  const handleShowAbout = useCallback(async () => {
    if (currentView === 'editor' && !(await confirmLeaveEditor('Discard and open About'))) return;
    setAboutReturnView(currentView);
    setCurrentView('about');
  }, [currentView, confirmLeaveEditor]);

  const handleBack = useCallback(() => {
    setErrorMessage(null);
    switch (currentView) {
      case 'about':
        setCurrentView(aboutReturnView);
        return;
      case 'quickstart':
      case 'provider-select':
        setCurrentView('welcome');
        break;
      case 'connect':
        setCurrentView('provider-select');
        setSelectedProvider(null);
        break;
      case 'editor':
        handleDisconnect();
        setCurrentView('welcome');
        break;
      default:
        setCurrentView('welcome');
    }
  }, [currentView, aboutReturnView, setErrorMessage, setSelectedProvider, handleDisconnect]);

  // A screen change that unmounts the focused control (Connect, Quick Start,
  // Back) leaves focus on <body>; put it on the new screen's main. UI-055.
  const firstView = useRef(true);
  useEffect(() => {
    if (firstView.current) { firstView.current = false; return; }
    return focusScreen();
  }, [currentView]);

  // A control removed while focused (a deleted item's Delete button) leaves
  // focus on <body>; put it on the visible pane's region. UI-055.
  useEffect(() => installFocusRescue(), []);

  // The window title follows the screen, table and pane (WCAG 2.4.2), naming
  // the table as the editor does.
  const tableLabels = useTableLabels(currentView === 'editor' && profilesResolved ? paneFetcher : null);
  useEffect(() => {
    const paneLabel = editorPane === 'graphql' ? null : EDITOR_PANES.find(([pane]) => pane === editorPane)?.[1] ?? null;
    document.title = documentTitle({ screen: currentView, connectionName: connectionInfo?.name, paneLabel, editorPath, tableLabels });
  }, [currentView, connectionInfo?.name, editorPane, editorPath, tableLabels]);

  const [retrying, setRetrying] = useState<{ server: string; message: string } | null>(null);
  const [retryFailedFor, setRetryFailedFor] = useState<string | null>(null);

  const handleDisconnectClick = useCallback(async () => {
    if (!(await confirmLeaveEditor('Disconnect'))) return;
    handleBack();
  }, [confirmLeaveEditor, handleBack]);

  // While a Retry runs, the connect flow clears its message; the banner keeps the
  // failed one on screen so the Retry button (and the keyboard focus on it) is
  // never unmounted. Focus fell to <body> when the retry failed again.
  const bannerMessage = errorMessage ?? retrying?.message ?? null;
  const bannerRetryServer = retryVaultServer ?? retrying?.server ?? null;
  const errorBanner = bannerMessage && (
    <div className="bifrost-error-banner" role="alert">
      <span className="bifrost-error-banner__icon">!</span>
      <span className="bifrost-error-banner__message">{bannerMessage}</span>
      {bannerRetryServer && (
        <button
          type="button"
          className="bifrost-error-banner__retry"
          // aria-disabled, not disabled: a disabled button drops its focus.
          aria-disabled={retrying ? true : undefined}
          onClick={() => {
            if (retrying || !errorMessage) return;
            const attempt = { server: bannerRetryServer, message: errorMessage };
            setRetryFailedFor(null);
            setRetrying(attempt);
            // The flow reports its own failure (errorMessage); a retry that
            // ended with this server's failure still showing has failed.
            void handleConnectVaultServer(attempt.server).finally(() => {
              setRetrying(null);
              setRetryFailedFor(attempt.server);
            });
          }}
        >
          {retrying ? 'Retrying…' : 'Retry'}
        </button>
      )}
      {/* The message is the same after a failed retry, so the alert would not
          announce again: say that it failed. */}
      <span role="status" className="bifrost-sr-only">{!retrying && retryVaultServer && retryVaultServer === retryFailedFor ? 'Retry failed.' : ''}</span>
      <button
        className="bifrost-error-banner__dismiss"
        onClick={(event) => {
          // The banner unmounts with the button: focus its screen's main
          // region rather than letting it fall to <body>.
          const main = event.currentTarget.closest('main');
          setErrorMessage(null);
          setConnectionState('idle');
          setRetryFailedFor(null);
          main?.focus();
        }}
        aria-label="Dismiss error"
      >
        &times;
      </button>
    </div>
  );

  // The theme switch on every screen before the editor (the editor's header
  // has its own), so the theme can be chosen before connecting.
  const themeBar = (
    <div className="bifrost-preconnect-bar">
      <ThemeSwitch />
    </div>
  );

  if (currentView === 'about') {
    return (
      <main className="bifrost-connection-container" tabIndex={-1}>
        {errorBanner}
        {themeBar}
        <AboutPanel onBack={handleBack} />
      </main>
    );
  }

  if (currentView === 'quickstart') {
    return (
      <main className="bifrost-connection-container" tabIndex={-1}>
        {errorBanner}
        {themeBar}
        <QuickStart
          onLaunch={handleQuickStartLaunch}
          onBack={handleBack}
          isLaunching={isLaunching}
          launchProgress={launchProgress}
        />
      </main>
    );
  }

  if (currentView === 'provider-select') {
    return (
      <main className="bifrost-connection-container" tabIndex={-1}>
        {errorBanner}
        {themeBar}
        <ProviderSelect
          onProviderSelect={handleProviderSelect}
          onBack={handleBack}
        />
      </main>
    );
  }

  if (currentView === 'connect' && selectedProvider) {
    return (
      <main className="bifrost-connection-container" tabIndex={-1}>
        {errorBanner}
        {themeBar}
        <ConnectionForm
          provider={selectedProvider}
          onConnect={handleConnect}
          onTestConnection={handleTestConnection}
          onBack={handleBack}
        />
      </main>
    );
  }

  const connectingPlaceholder = (
    <div className="bifrost-editor-loading" style={{ padding: 24, opacity: 0.7 }}>
      Connecting…
    </div>
  );
  // The data editor renders its own <main> (edit-db's main-frame); every other
  // pane gets one here. Hidden deck cards are display:none, so each screen
  // exposes exactly one main landmark.
  const renderPane = (pane: EditorPane) =>
    pane === 'graphql' ? paneContent(pane) : (
      // A closed dialog whose opener is gone (a deleted report's Delete button)
      // returns focus here, not to <body> (edit-db's restoreFocus).
      <main id={paneMainId(pane)} className="bifrost-pane" tabIndex={-1} data-dialog-focus-fallback>{paneContent(pane)}</main>
    );
  const paneContent = (pane: EditorPane) => {
    switch (pane) {
      case 'sql':
        return <SqlConsole provider={connectionInfo?.provider} />;
      case 'dba':
        return <DbaPane navigation={dbaNavigation} focus={dbaFocus} />;
      case 'metadata':
        return <MetadataPane onApplied={handleProfileApplied} />;
      case 'assistant':
        // Keyed by the profile: another profile is another conversation, over another schema.
        return (
          <AssistantPane
            key={serverProfile ?? ''}
            fetcher={paneFetcher}
            serverProfile={serverProfile}
            profileLabel={activeProfile.label}
            connectionName={connectionInfo?.name}
            onOpenTable={handleOpenTableView}
            onOpenChart={handleOpenChart}
            onOpenPivot={handleOpenPivot}
            onOpenDashboards={handleOpenDashboards}
            onOpenMetadata={sqlBridgeAvailable ? handleOpenMetadata : undefined}
          />
        );
      case 'builder':
        return (
          <QueryBuilderWorkspace
            activeId={activeSavedQueryId}
            reloadToken={savedQueryListToken}
            onOpenSaved={handleOpenSavedQuery}
            openRequest={savedQueryToOpen}
            onOpenHandled={handleSavedQueryOpenHandled}
            onActiveChange={setActiveSavedQueryId}
            onStoreChanged={handleSavedQueryStoreChanged}
            seedTable={builderSeedTable}
            onSeedHandled={() => setBuilderSeedTable(null)}
          />
        );
      case 'forms':
        return <FormBuilderPane fetcher={paneFetcher ?? undefined} />;
      case 'reports':
        return paneFetcher ? <ReportsPane fetcher={paneFetcher} /> : connectingPlaceholder;
      case 'charts':
        return paneFetcher
          ? <ChartPane fetcher={paneFetcher} initialDefinition={chartToOpen?.definition ?? null} initialName={chartToOpen?.title} onInitialDefinitionConsumed={() => setChartToOpen(null)} onDrill={handleOpenTableView} />
          : connectingPlaceholder;
      case 'pivot':
        return paneFetcher ? <PivotPane fetcher={paneFetcher} initialDefinition={pivotToOpen?.definition ?? null} initialName={pivotToOpen?.title} onInitialDefinitionConsumed={() => setPivotToOpen(null)} onDrill={handleOpenTableView} /> : connectingPlaceholder;
      case 'dashboards':
        return paneFetcher ? <DashboardPane fetcher={paneFetcher} openDashboardId={dashboardToOpen} onOpenDashboardConsumed={() => setDashboardToOpen(null)} onOpenTable={handleOpenDiagramTable} onDrill={handleOpenTableView} /> : connectingPlaceholder;
      case 'erd':
        return paneFetcher
          ? <ErdPane fetcher={paneFetcher} onOpenTable={handleOpenDiagramTable} initialFilter={erdFocusTable} onInitialFilterConsumed={() => setErdFocusTable(null)} />
          : connectingPlaceholder;
      case 'graphql':
      default:
        // `editorFetcher` is null unless the published transport was built
        // from the current mode AND the current profile's paths, so a mode
        // toggle or a profile switch unmounts the editor for the render in
        // between and remounts it on the new transport. That is what keeps
        // its once-per-mount schema query off the superseded endpoint — and
        // off the old, now-closed transport ("BinaryTransport is closed").
        return editorFetcher && profilesResolved ? (
          <PathProvider externalPath={editorPath} onChange={handleEditorLocation}>
            <Editor
              key={`${editorKey}-${transportMode}-${editorRouteToken}`}
              uiPath={editorPath}
              fetcher={editorFetcher}
              showStats
              tableActions={editorTableActions}
              saveFile={editorSaveFile}
              onUnsavedChange={handleEditorUnsavedChange}
              // "Copy as SQL INSERT" quotes for the engine this connection talks to.
              sqlDialect={connectionInfo?.provider}
              // The shell's SkipToContent is the page's first Tab stop; the
              // editor's own link would be a second one behind the header.
              skipLink={false}
            />
          </PathProvider>
        ) : connectingPlaceholder;
    }
  };

  if (currentView === 'editor') {
    return (
      <div className="app-container">
        <SkipToContent pane={editorPane} />
        <EditorHeader
          connectionInfo={connectionInfo}
          apiProfiles={apiProfiles}
          profilesUnavailable={profilesUnavailable}
          activeProfileId={activeProfileId}
          onSelectProfile={handleSelectProfile}
          transportMode={transportMode}
          transportConnected={transportConnected}
          onToggleTransport={handleToggleTransport}
          sqlBridgeAvailable={sqlBridgeAvailable}
          editorPane={editorPane}
          onSelectPane={setEditorPane}
          onShowAbout={handleShowAbout}
          onDisconnect={handleDisconnectClick}
          onOpenSearch={searchAvailable ? () => openSearch() : undefined}
        />
        {/*
          The Editor from @standardbeagle/edit-db accepts a `fetcher` prop
          implementing its GraphQLFetcher interface. We inject a
          TransportGraphQLFetcher that delegates to the selected QueryTransport,
          so every editor data path (schema introspection, table data,
          mutations, stats) routes through the active HTTP/JSON or binary
          WebSocket transport. Toggling the header control rebuilds the
          transport and remounts the editor (via the transportMode key) so new
          queries flow over the newly selected mode.
        */}
        {flows.connectionState === 'connecting' ? (
          // A restored vault session is still being re-activated on the server.
          <main id={paneMainId(editorPane)} className="bifrost-pane" tabIndex={-1}>
            <div className="bifrost-editor-loading" role="status" style={{ padding: 24, opacity: 0.7 }}>
              Reconnecting to {connectionInfo?.name ?? 'the saved connection'}…
            </div>
          </main>
        ) : (
          // Every pane stays mounted once shown (see PaneDeck): a switch hides
          // the others instead of unmounting them, so their work survives.
          // Keyed by the connection: a new database starts every pane fresh.
          <UnsavedWorkProvider store={unsavedWork}>
            <GridEditsReport dirty={gridEditsDirty} />
            <GlobalSearchContext.Provider value={searchAvailable ? openSearch : null}>
              <PaneDeck key={editorKey} active={editorPane} render={renderPane} />
            </GlobalSearchContext.Provider>
          </UnsavedWorkProvider>
        )}
        {searchAvailable && (
          <GlobalSearch key={editorKey} open={search.open} initialQuery={search.query} onClose={closeSearch} navigation={searchNavigation} />
        )}
        {dialogs}
        {shellNotice && <ShellNotice message={shellNotice} />}
      </div>
    );
  }

  // Welcome view (default)
  return (
    <main className="bifrost-welcome-container" tabIndex={-1}>
      {errorBanner}
      {themeBar}
      <WelcomePanel
        onConnectClick={() => { setErrorMessage(null); setCurrentView('provider-select'); }}
        onQuickStart={handleTryItNow}
        recentConnections={recentConnections}
        onSelectRecentConnection={handleSelectRecentConnection}
        onRemoveRecentConnection={handleRemoveRecentConnection}
        onClearRecentConnections={handleClearRecentConnections}
        vaultServers={vaultServers}
        onConnectVaultServer={handleConnectVaultServer}
        onShowAbout={handleShowAbout}
      />
    </main>
  );
}
