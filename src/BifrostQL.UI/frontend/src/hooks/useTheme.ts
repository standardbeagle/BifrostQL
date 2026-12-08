import { useSyncExternalStore } from 'react';
import { themeStore, type ResolvedTheme, type ThemePreference } from '../lib/theme';

/** The user's theme preference and a setter that applies and persists it. */
export function useThemePreference(): [ThemePreference, (preference: ThemePreference) => void] {
  const preference = useSyncExternalStore(themeStore.subscribe, themeStore.getPreference);
  return [preference, themeStore.setPreference];
}

/**
 * The theme on screen now (System resolved against the OS), for code that must
 * pick a value rather than read a CSS token: CodeMirror's `dark` flag, React
 * Flow's colour mode, the ER diagram's export palette.
 */
export function useResolvedTheme(): ResolvedTheme {
  return useSyncExternalStore(themeStore.subscribe, themeStore.getResolved);
}
