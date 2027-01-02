import { humanizeTableName } from '@bifrostql/react';

/** index.html's title: what the window reads before any connection. */
export const BASE_TITLE = 'BifrostQL - Database Explorer';

export type AppScreen = 'welcome' | 'quickstart' | 'provider-select' | 'connect' | 'about' | 'editor';

const SCREEN_TITLES: Record<Exclude<AppScreen, 'editor'>, string> = {
  welcome: BASE_TITLE,
  quickstart: 'Quick Start · BifrostQL',
  'provider-select': 'Connect to a database · BifrostQL',
  connect: 'Connect to a database · BifrostQL',
  about: 'About · BifrostQL',
};

export interface DocumentTitleInput {
  screen: AppScreen;
  connectionName?: string | null;
  /** The editor pane's visible label, or null for the data editor pane. */
  paneLabel?: string | null;
  /** The editor's route (`/posts?filter=…`), whose first segment is the open table. */
  editorPath?: string | null;
  /** Each table's label as the editor shows it, by route name; see useTableLabels. */
  tableLabels?: ReadonlyMap<string, string>;
}

/**
 * The window title for the current screen (WCAG 2.4.2 Page Titled): screen
 * readers announce it on change and it names the window in the task switcher.
 * The data editor names the open table; the other panes their own label.
 */
export function documentTitle({ screen, connectionName, paneLabel, editorPath, tableLabels }: DocumentTitleInput): string {
  if (screen !== 'editor') return SCREEN_TITLES[screen];
  const parts: string[] = [];
  if (paneLabel) {
    parts.push(paneLabel);
  } else {
    const segment = (editorPath ?? '').split(/[?#]/)[0].split('/').filter(Boolean)[0];
    if (segment) {
      let table = segment;
      try { table = decodeURIComponent(segment); } catch { /* keep the raw segment */ }
      // The humanized name until the schema has answered.
      parts.push(tableLabels?.get(table) ?? humanizeTableName(table));
    }
  }
  if (connectionName) parts.push(connectionName);
  parts.push('BifrostQL');
  return parts.join(' · ');
}
