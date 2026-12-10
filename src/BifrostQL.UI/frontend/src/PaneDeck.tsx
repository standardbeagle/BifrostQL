import { createContext, useContext, useEffect, useRef, useState, type ReactNode } from 'react';

/**
 * The editor's panes (grid, SQL console, query builder, form builder, reports,
 * charts, pivot, dashboards, ERD) as a deck of cards: a pane mounts the first
 * time it is shown and then stays mounted, hidden, while another pane is in
 * front. This is the ONE mechanism that keeps a pane's work across a switch:
 * the SQL text and its results, a query-builder design, a chart being edited,
 * staged grid edits. Before it, the shell rendered only the active pane, so
 * every switch unmounted the others and threw that state away.
 *
 * A hidden card is `hidden` (display: none), so it is out of the layout, the
 * tab order and the accessibility tree. Mount the deck under a key that changes
 * with the connection: a new database starts every pane fresh.
 */
export interface PaneDeckProps<K extends string> {
  active: K;
  /** Renders one pane. Called for every pane shown so far, not only the active one. */
  render: (pane: K) => ReactNode;
}

const PaneActiveContext = createContext(true);

export function PaneDeck<K extends string>({ active, render }: PaneDeckProps<K>) {
  const [shown, setShown] = useState<K[]>([active]);
  // Adjusted during render, not in an effect, so a newly chosen pane paints in
  // the same frame the button was pressed.
  const panes = shown.includes(active) ? shown : [...shown, active];
  if (panes !== shown) setShown(panes);
  return <>
    {panes.map((pane) => (
      <div key={pane} className="bifrost-pane-slot" data-pane={pane} hidden={pane !== active}>
        <PaneActiveContext.Provider value={pane === active}>{render(pane)}</PaneActiveContext.Provider>
      </div>
    ))}
  </>;
}

/**
 * Narrows "in front" for a part of a pane that keeps hidden sub-views mounted (the
 * Performance pane's sub-tabs): inside, `usePaneActive()` is true only while the
 * enclosing pane is in front AND `active` is true.
 */
export function PaneActiveScope({ active, children }: { active: boolean; children: ReactNode }) {
  const outer = useContext(PaneActiveContext);
  return <PaneActiveContext.Provider value={outer && active}>{children}</PaneActiveContext.Provider>;
}

/** True while the pane this component lives in is the one in front. */
export function usePaneActive(): boolean {
  return useContext(PaneActiveContext);
}

/**
 * Runs `onReturn` each time the enclosing pane comes back to the front (not on
 * its first mount). A pane that lists saved objects uses it to pick up what
 * another pane saved meanwhile: a kept-alive pane no longer remounts, so a
 * list read once on mount would go stale.
 */
export function usePaneReturn(onReturn: () => void): void {
  const active = usePaneActive();
  const wasActive = useRef(active);
  const callback = useRef(onReturn);
  useEffect(() => { callback.current = onReturn; });
  useEffect(() => {
    if (active && !wasActive.current) callback.current();
    wasActive.current = active;
  }, [active]);
}
