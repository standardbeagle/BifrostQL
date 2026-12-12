import { useEffect, useId, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from 'react';
import { PaneActiveScope } from '../PaneDeck';
import { AdvisorView } from './advisor/AdvisorView';
import { DataIssuesView } from './dataissues/DataIssuesView';
import { DbaNavigationContext, type DbaNavigation, type DbaTableFocus } from './dba-navigation';
import { ExplorerView } from './explorer/ExplorerView';
import { IndexHealthView } from './indexes/IndexHealthView';
import { MonitorView } from './monitor/MonitorView';
import { QueriesView } from './queries/QueriesView';
import { RecordingView } from './recording/RecordingView';
import { ViewDiffView } from './viewdiff/ViewDiffView';
import { FIND_COLUMN_QUERY, useOpenSearch } from '../search/search-context';
import './dba.css';
import './datatools.css';

export type DbaTab = 'explorer' | 'indexes' | 'queries' | 'recording' | 'advisor' | 'monitor' | 'viewdiff' | 'dataissues';

/** The sub-tabs in order, with their labels. Slices add their content inside their own view, not here. */
export const DBA_TABS = [
  ['explorer', 'Explorer'],
  ['indexes', 'Index health'],
  ['queries', 'Queries'],
  ['recording', 'Recording'],
  ['advisor', 'Advisor'],
  ['monitor', 'Monitor'],
  ['viewdiff', 'View diff'],
  ['dataissues', 'Data issues'],
] as const satisfies readonly (readonly [DbaTab, string])[];

function renderTab(tab: DbaTab, focus: DbaTableFocus | null): ReactNode {
  switch (tab) {
    case 'explorer': return <ExplorerView />;
    case 'indexes': return <IndexHealthView />;
    case 'queries': return <QueriesView />;
    case 'recording': return <RecordingView />;
    case 'advisor': return <AdvisorView />;
    case 'monitor': return <MonitorView />;
    case 'viewdiff': return <ViewDiffView focus={focus?.tab === 'viewdiff' ? focus : null} />;
    case 'dataissues': return <DataIssuesView focus={focus?.tab === 'dataissues' ? focus : null} />;
  }
}

/**
 * The Performance pane: a WAI-ARIA tab set over the six DBA views. A view mounts the first
 * time its tab is chosen and stays mounted (like the editor's PaneDeck), so a scan or a
 * recording survives a tab switch; a hidden view reads `usePaneActive()` as false, which
 * pauses its polling. Arrow keys, Home and End move between tabs.
 */
export interface DbaPaneProps {
  /** Jumps out of the pane (Data pane, ER diagram); absent ones hide their buttons. */
  navigation?: Omit<DbaNavigation, 'focusTable'>;
  /** A table to show in a data-tools tab when the pane opens (the Data pane's table menu). */
  focus?: DbaTableFocus | null;
}

export function DbaPane({ navigation, focus: requestedFocus = null }: DbaPaneProps = {}) {
  const [active, setActive] = useState<DbaTab>(requestedFocus?.tab ?? 'explorer');
  const [shown, setShown] = useState<DbaTab[]>([requestedFocus?.tab ?? 'explorer']);
  const [focus, setFocus] = useState<DbaTableFocus | null>(requestedFocus);
  const openSearch = useOpenSearch();
  const nonce = useRef(requestedFocus?.nonce ?? 0);
  const tabRefs = useRef(new Map<DbaTab, HTMLButtonElement>());
  const baseId = useId();

  const choose = (tab: DbaTab, focus = false) => {
    setActive(tab);
    setShown((current) => (current.includes(tab) ? current : [...current, tab]));
    if (focus) tabRefs.current.get(tab)?.focus();
  };

  // A new request from the shell (same table again included: its nonce moves).
  useEffect(() => {
    if (!requestedFocus) return;
    nonce.current = Math.max(nonce.current, requestedFocus.nonce);
    setFocus(requestedFocus);
    choose(requestedFocus.tab);
    // eslint-disable-next-line react-hooks/exhaustive-deps -- a request is identified by its nonce
  }, [requestedFocus?.nonce]);

  const nav = useMemo<DbaNavigation>(() => ({
    ...navigation,
    focusTable: (next) => {
      nonce.current += 1;
      setFocus({ ...next, nonce: nonce.current });
      choose(next.tab);
    },
  }), [navigation]);

  // Ctrl+Shift+F (Cmd+Shift+F) anywhere in the pane opens the whole-database search on columns
  // (Find column is its column slice; the shell owns the dialog).
  const onPaneKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (openSearch && (event.ctrlKey || event.metaKey) && event.shiftKey && event.key.toLowerCase() === 'f') {
      event.preventDefault();
      openSearch(FIND_COLUMN_QUERY);
    }
  };

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    const index = DBA_TABS.findIndex(([tab]) => tab === active);
    const last = DBA_TABS.length - 1;
    const next =
      event.key === 'ArrowRight' ? (index + 1) % DBA_TABS.length
        : event.key === 'ArrowLeft' ? (index - 1 + DBA_TABS.length) % DBA_TABS.length
          : event.key === 'Home' ? 0
            : event.key === 'End' ? last
              : null;
    if (next === null) return;
    event.preventDefault();
    choose(DBA_TABS[next][0], true);
  };

  return (
    <DbaNavigationContext.Provider value={nav}>
    <div className="dba-pane" onKeyDown={onPaneKeyDown}>
      <div className="dba-pane__header">
        <h2 className="dba-pane__title">Performance</h2>
        {openSearch && (
          <button type="button" className="dba-dt-button" aria-keyshortcuts="Control+Shift+F" onClick={() => openSearch(FIND_COLUMN_QUERY)}>
            Find column
          </button>
        )}
      </div>
      <div role="tablist" aria-label="Performance views" className="dba-tabs" onKeyDown={onKeyDown}>
        {DBA_TABS.map(([tab, label]) => (
          <button
            key={tab}
            ref={(el) => { if (el) tabRefs.current.set(tab, el); else tabRefs.current.delete(tab); }}
            type="button"
            role="tab"
            id={`${baseId}-tab-${tab}`}
            aria-selected={tab === active}
            aria-controls={`${baseId}-panel-${tab}`}
            tabIndex={tab === active ? 0 : -1}
            className="dba-tab"
            data-dba-tab={tab}
            onClick={() => choose(tab)}
          >
            {label}
          </button>
        ))}
      </div>
      {DBA_TABS.filter(([tab]) => shown.includes(tab)).map(([tab, label]) => (
        <section
          key={tab}
          role="tabpanel"
          id={`${baseId}-panel-${tab}`}
          aria-labelledby={`${baseId}-tab-${tab}`}
          hidden={tab !== active}
          className="dba-panel"
          data-dba-panel={tab}
          tabIndex={0}
        >
          <h3 className="dba-panel__title">{label}</h3>
          <PaneActiveScope active={tab === active}>{renderTab(tab, focus)}</PaneActiveScope>
        </section>
      ))}
    </div>
    </DbaNavigationContext.Provider>
  );
}
