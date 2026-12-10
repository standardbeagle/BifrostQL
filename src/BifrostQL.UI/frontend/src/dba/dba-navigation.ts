import { createContext, useContext } from 'react';

/** A column filter the Data pane's grid understands (`cf` in its URL): the GraphQL column, an operator, a value. */
export interface DbaGridFilter {
  column: string;
  operator: string;
  value: unknown;
}

/** A request to show one table in a data-tools view (from the palette, the Data pane's table menu or a finder). */
export interface DbaTableFocus {
  tab: 'viewdiff' | 'dataissues';
  schema: string;
  table: string;
  /** Bumped per request, so asking for the same table again still lands. */
  nonce: number;
}

/**
 * The jumps a Performance view can make out of the pane. The shell (App) supplies them; a
 * view whose jump is absent leaves its button out rather than showing a dead one.
 */
export interface DbaNavigation {
  /** Opens the table in the Data pane (by GraphQL name), filtered when filters are given. */
  openTable?: (graphQlTable: string, filters?: DbaGridFilter[]) => void;
  /** Opens the ER diagram focused on the table (by GraphQL name). */
  openDiagram?: (graphQlTable: string) => void;
  /** Shows a table in one of the pane's own data-tools tabs. */
  focusTable?: (focus: Omit<DbaTableFocus, 'nonce'>) => void;
}

export const DbaNavigationContext = createContext<DbaNavigation>({});

export const useDbaNavigation = () => useContext(DbaNavigationContext);
