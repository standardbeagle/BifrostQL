import { useId, useRef, useState, type KeyboardEvent, type ReactNode } from 'react';
import { PaneActiveScope } from '../PaneDeck';
import { AdvisorView } from './advisor/AdvisorView';
import { ExplorerView } from './explorer/ExplorerView';
import { IndexHealthView } from './indexes/IndexHealthView';
import { MonitorView } from './monitor/MonitorView';
import { QueriesView } from './queries/QueriesView';
import { RecordingView } from './recording/RecordingView';
import './dba.css';

export type DbaTab = 'explorer' | 'indexes' | 'queries' | 'recording' | 'advisor' | 'monitor';

/** The sub-tabs in order, with their labels. Slices add their content inside their own view, not here. */
export const DBA_TABS = [
  ['explorer', 'Explorer'],
  ['indexes', 'Index health'],
  ['queries', 'Queries'],
  ['recording', 'Recording'],
  ['advisor', 'Advisor'],
  ['monitor', 'Monitor'],
] as const satisfies readonly (readonly [DbaTab, string])[];

function renderTab(tab: DbaTab): ReactNode {
  switch (tab) {
    case 'explorer': return <ExplorerView />;
    case 'indexes': return <IndexHealthView />;
    case 'queries': return <QueriesView />;
    case 'recording': return <RecordingView />;
    case 'advisor': return <AdvisorView />;
    case 'monitor': return <MonitorView />;
  }
}

/**
 * The Performance pane: a WAI-ARIA tab set over the six DBA views. A view mounts the first
 * time its tab is chosen and stays mounted (like the editor's PaneDeck), so a scan or a
 * recording survives a tab switch; a hidden view reads `usePaneActive()` as false, which
 * pauses its polling. Arrow keys, Home and End move between tabs.
 */
export function DbaPane() {
  const [active, setActive] = useState<DbaTab>('explorer');
  const [shown, setShown] = useState<DbaTab[]>(['explorer']);
  const tabRefs = useRef(new Map<DbaTab, HTMLButtonElement>());
  const baseId = useId();

  const choose = (tab: DbaTab, focus = false) => {
    setActive(tab);
    setShown((current) => (current.includes(tab) ? current : [...current, tab]));
    if (focus) tabRefs.current.get(tab)?.focus();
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
    <div className="dba-pane">
      <h2 className="dba-pane__title">Performance</h2>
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
          <PaneActiveScope active={tab === active}>{renderTab(tab)}</PaneActiveScope>
        </section>
      ))}
    </div>
  );
}
