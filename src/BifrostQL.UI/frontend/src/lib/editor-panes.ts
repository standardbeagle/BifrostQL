export type EditorPane = 'graphql' | 'sql' | 'builder' | 'forms' | 'reports' | 'erd' | 'charts' | 'pivot' | 'dashboards';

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
] as const satisfies readonly (readonly [EditorPane, string])[];
