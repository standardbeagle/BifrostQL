import { createContext, useContext } from 'react';

/** Opens the whole-database search, optionally with text in the box (Find column passes `kind:column `). */
export type OpenSearch = (query?: string) => void;

/** The shell's opener; null where no shell provides one (a pane rendered on its own). */
export const GlobalSearchContext = createContext<OpenSearch | null>(null);

export const useOpenSearch = () => useContext(GlobalSearchContext);

/** The box text Find column opens the search with: the column kind, caret after it. */
export const FIND_COLUMN_QUERY = 'kind:column ';
