/**
 * The desktop UI's colour theme: the user's preference (System, Light or Dark),
 * the theme it resolves to, and the one place that applies it to the page.
 *
 * - The preference persists beside the transport choice in localStorage
 *   (`bifrost-ui:theme`). Missing, malformed or unreadable storage means System.
 * - System follows `prefers-color-scheme` and updates live when the OS changes.
 * - index.html runs the same resolution in an inline script before first paint,
 *   so neither theme flashes the other. theme.test.ts pins that script to
 *   {@link resolveTheme} and {@link applyTheme}; change them together.
 *
 * Applying a theme sets `html.dark` or `html.light`: app.css keys its palette on
 * those classes, and edit-db's `dark:` variants key on `.dark`.
 */

export type ThemePreference = 'system' | 'light' | 'dark';
export type ResolvedTheme = 'light' | 'dark';

/** localStorage key the theme switch reads and writes (index.html reads it too). */
export const THEME_STORAGE_KEY = 'bifrost-ui:theme';

export const THEME_PREFERENCES: readonly ThemePreference[] = ['system', 'light', 'dark'];

const DARK_QUERY = '(prefers-color-scheme: dark)';

/** Coerces a stored value into a preference: anything unrecognised is System. */
export function normalizeThemePreference(raw: string | null | undefined): ThemePreference {
  return raw === 'light' || raw === 'dark' || raw === 'system' ? raw : 'system';
}

/**
 * The theme a preference shows. System with no media query support (an old
 * WebView) is dark, the theme the app shipped with.
 */
export function resolveTheme(preference: ThemePreference, systemDark: boolean | null): ResolvedTheme {
  if (preference !== 'system') return preference;
  return systemDark === false ? 'light' : 'dark';
}

function safeLocalStorage(): Storage | null {
  try {
    return typeof window !== 'undefined' ? window.localStorage : null;
  } catch {
    return null;
  }
}

export function loadThemePreference(storage: Pick<Storage, 'getItem'> | null = safeLocalStorage()): ThemePreference {
  try {
    return normalizeThemePreference(storage?.getItem(THEME_STORAGE_KEY));
  } catch {
    return 'system';
  }
}

export function saveThemePreference(preference: ThemePreference, storage: Pick<Storage, 'setItem'> | null = safeLocalStorage()): void {
  try {
    storage?.setItem(THEME_STORAGE_KEY, preference);
  } catch {
    // Blocked storage or quota: the choice still applies for this session.
  }
}

/** Puts the resolved theme on <html>: its class, and `color-scheme` for native controls. */
export function applyTheme(root: HTMLElement, theme: ResolvedTheme): void {
  root.classList.toggle('dark', theme === 'dark');
  root.classList.toggle('light', theme === 'light');
  root.style.colorScheme = theme;
}

function systemQuery(): MediaQueryList | null {
  return typeof window !== 'undefined' && typeof window.matchMedia === 'function' ? window.matchMedia(DARK_QUERY) : null;
}

type Listener = () => void;

/**
 * The app-wide theme state. One instance ({@link themeStore}) backs every
 * consumer, so the header switch, the SQL editor and the ER diagram never
 * disagree about the theme.
 */
export class ThemeStore {
  private preference: ThemePreference;
  private systemDark: boolean | null;
  private readonly listeners = new Set<Listener>();
  private query: MediaQueryList | null = null;

  constructor(
    private readonly storage: Pick<Storage, 'getItem' | 'setItem'> | null = safeLocalStorage(),
    private readonly getQuery: () => MediaQueryList | null = systemQuery,
    private readonly root: () => HTMLElement | null = () => (typeof document !== 'undefined' ? document.documentElement : null),
  ) {
    this.preference = loadThemePreference(storage);
    this.systemDark = getQuery()?.matches ?? null;
  }

  getPreference = (): ThemePreference => this.preference;

  getResolved = (): ResolvedTheme => resolveTheme(this.preference, this.systemDark);

  setPreference = (preference: ThemePreference): void => {
    if (preference === this.preference) return;
    this.preference = preference;
    saveThemePreference(preference, this.storage);
    this.apply();
  };

  subscribe = (listener: Listener): (() => void) => {
    this.listeners.add(listener);
    if (this.listeners.size === 1) this.watchSystem();
    return () => {
      this.listeners.delete(listener);
      if (this.listeners.size === 0) this.unwatchSystem();
    };
  };

  /** Applies the current theme to <html> and tells subscribers. */
  apply(): void {
    const root = this.root();
    if (root) applyTheme(root, this.getResolved());
    for (const listener of [...this.listeners]) listener();
  }

  private readonly onSystemChange = (event: MediaQueryListEvent): void => {
    this.systemDark = event.matches;
    if (this.preference === 'system') this.apply();
  };

  private watchSystem(): void {
    this.query = this.getQuery();
    if (!this.query) return;
    // The OS may have changed while nobody listened.
    this.systemDark = this.query.matches;
    this.query.addEventListener('change', this.onSystemChange);
  }

  private unwatchSystem(): void {
    this.query?.removeEventListener('change', this.onSystemChange);
    this.query = null;
  }
}

export const themeStore = new ThemeStore();
