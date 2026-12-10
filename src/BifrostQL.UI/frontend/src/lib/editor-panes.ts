export type EditorPane = 'graphql' | 'sql' | 'builder' | 'forms' | 'reports' | 'erd' | 'charts' | 'pivot' | 'dashboards' | 'dba' | 'metadata' | 'assistant';

/** Every editor pane with its button label, in toolbar order. */
export const EDITOR_PANES = [
  // 'graphql' opens the data grid editor; labelled "GraphQL" it read as a
  // GraphQL query console (UI-042).
  ['graphql', 'Data'],
  ['sql', 'SQL'],
  ['builder', 'Query builder'],
  ['forms', 'Form builder'],
  ['reports', 'Reports'],
  ['charts', 'Charts'],
  ['pivot', 'Pivot'],
  ['dashboards', 'Dashboards'],
  ['erd', 'ER diagram'],
  ['dba', 'Performance'],
  ['metadata', 'Metadata'],
  ['assistant', 'Assistant'],
] as const satisfies readonly (readonly [EditorPane, string])[];

/** Panes that talk to the host's bridge directly; hidden when no bridge is available. */
export const BRIDGE_PANES: ReadonlySet<EditorPane> = new Set<EditorPane>(['sql', 'dba', 'metadata']);
