// @vitest-environment jsdom
import { describe, expect, it, vi } from 'vitest';
import indexHtml from '../../index.html?raw';
import {
  THEME_STORAGE_KEY,
  ThemeStore,
  applyTheme,
  loadThemePreference,
  normalizeThemePreference,
  resolveTheme,
  saveThemePreference,
} from './theme';

function memoryStorage(initial: Record<string, string> = {}) {
  const data = new Map(Object.entries(initial));
  return {
    getItem: (key: string) => data.get(key) ?? null,
    setItem: (key: string, value: string) => { data.set(key, value); },
    data,
  };
}

/** A MediaQueryList stand-in whose OS setting the test flips. */
function fakeQuery(matches: boolean) {
  const listeners = new Set<(event: MediaQueryListEvent) => void>();
  const query = {
    matches,
    addEventListener: vi.fn((_: string, l: (event: MediaQueryListEvent) => void) => listeners.add(l)),
    removeEventListener: vi.fn((_: string, l: (event: MediaQueryListEvent) => void) => listeners.delete(l)),
    flip(next: boolean) {
      query.matches = next;
      for (const l of [...listeners]) l({ matches: next } as MediaQueryListEvent);
    },
    listenerCount: () => listeners.size,
  };
  return query;
}

const throwingStorage = {
  getItem: () => { throw new Error('blocked'); },
  setItem: () => { throw new Error('blocked'); },
};

describe('theme preference', () => {
  it('reads only the three known values; anything else is System', () => {
    expect(normalizeThemePreference('light')).toBe('light');
    expect(normalizeThemePreference('dark')).toBe('dark');
    expect(normalizeThemePreference('system')).toBe('system');
    for (const junk of [null, undefined, '', 'Light', 'blue']) expect(normalizeThemePreference(junk)).toBe('system');
  });

  it('resolves System against the OS, and to dark when the OS cannot say', () => {
    expect(resolveTheme('system', true)).toBe('dark');
    expect(resolveTheme('system', false)).toBe('light');
    expect(resolveTheme('system', null)).toBe('dark');
    expect(resolveTheme('light', true)).toBe('light');
    expect(resolveTheme('dark', false)).toBe('dark');
  });

  it('persists under bifrost-ui:theme and survives blocked storage', () => {
    const storage = memoryStorage();
    saveThemePreference('light', storage);
    expect(storage.data.get(THEME_STORAGE_KEY)).toBe('light');
    expect(loadThemePreference(storage)).toBe('light');
    expect(() => saveThemePreference('dark', throwingStorage)).not.toThrow();
    expect(loadThemePreference(throwingStorage)).toBe('system');
    expect(loadThemePreference(null)).toBe('system');
  });

  it('puts exactly one theme class and the matching color-scheme on <html>', () => {
    const root = document.createElement('html');
    root.className = 'dark other';
    applyTheme(root, 'light');
    expect([...root.classList].sort()).toEqual(['light', 'other']);
    expect(root.style.colorScheme).toBe('light');
    applyTheme(root, 'dark');
    expect([...root.classList].sort()).toEqual(['dark', 'other']);
    expect(root.style.colorScheme).toBe('dark');
  });
});

describe('ThemeStore', () => {
  function setup(stored: Record<string, string>, osDark: boolean) {
    const storage = memoryStorage(stored);
    const query = fakeQuery(osDark);
    const root = document.createElement('html');
    const store = new ThemeStore(storage, () => query as unknown as MediaQueryList, () => root);
    return { storage, query, root, store };
  }

  it('starts from the saved choice', () => {
    expect(setup({ [THEME_STORAGE_KEY]: 'light' }, true).store.getResolved()).toBe('light');
    expect(setup({}, false).store.getResolved()).toBe('light');
    expect(setup({}, true).store.getResolved()).toBe('dark');
  });

  it('applies, persists and notifies when the user chooses', () => {
    const { storage, root, store } = setup({}, true);
    const listener = vi.fn();
    store.subscribe(listener);
    store.setPreference('light');
    expect(storage.data.get(THEME_STORAGE_KEY)).toBe('light');
    expect(root.classList.contains('light')).toBe(true);
    expect(root.classList.contains('dark')).toBe(false);
    expect(listener).toHaveBeenCalledTimes(1);
  });

  it('follows the OS live under System, and ignores it under an explicit choice', () => {
    const { query, root, store } = setup({}, true);
    const listener = vi.fn();
    const unsubscribe = store.subscribe(listener);
    query.flip(false);
    expect(store.getResolved()).toBe('light');
    expect(root.classList.contains('light')).toBe(true);
    expect(listener).toHaveBeenCalledTimes(1);

    store.setPreference('dark');
    listener.mockClear();
    query.flip(true);
    query.flip(false);
    expect(store.getResolved()).toBe('dark');
    expect(root.classList.contains('dark')).toBe(true);
    expect(listener).not.toHaveBeenCalled();

    // Back to System: the OS's current setting (light), not the one at startup.
    store.setPreference('system');
    expect(store.getResolved()).toBe('light');

    unsubscribe();
    expect(query.listenerCount()).toBe(0);
  });

  it('picks up an OS change made while nobody was subscribed', () => {
    const { query, store } = setup({}, true);
    query.matches = false;
    store.subscribe(() => {});
    expect(store.getResolved()).toBe('light');
  });
});

describe('index.html pre-paint script', () => {
  // The script runs before the bundle, so it cannot import theme.ts. This runs
  // it against every stored value and OS state and requires the same result as
  // applyTheme(resolveTheme(...)): the two cannot drift.
  const script = /<script>([\s\S]*?)<\/script>/.exec(indexHtml)?.[1] ?? '';

  function runScript(stored: string | null | 'throws', osDark: boolean | null) {
    const root = document.createElement('html');
    root.className = 'dark';
    const storage = stored === 'throws' ? throwingStorage : memoryStorage(stored === null ? {} : { [THEME_STORAGE_KEY]: stored });
    const win = osDark === null ? {} : { matchMedia: (q: string) => ({ matches: q === '(prefers-color-scheme: dark)' ? osDark : false }) };
    new Function('localStorage', 'window', 'document', script)(storage, win, { documentElement: root });
    return root;
  }

  it('is in the document head, ahead of the bundle', () => {
    expect(script).toContain(THEME_STORAGE_KEY);
    expect(indexHtml.indexOf(script)).toBeLessThan(indexHtml.indexOf('/src/main.tsx'));
    expect(indexHtml.indexOf(script)).toBeLessThan(indexHtml.indexOf('</head>'));
  });

  for (const stored of [null, 'system', 'light', 'dark', 'junk', 'throws'] as const) {
    for (const osDark of [true, false, null]) {
      it(`matches theme.ts for stored=${stored} os=${osDark === null ? 'unknown' : osDark ? 'dark' : 'light'}`, () => {
        const root = runScript(stored, osDark);
        const expected = document.createElement('html');
        expected.className = 'dark';
        const preference = stored === 'throws' ? 'system' : normalizeThemePreference(stored);
        applyTheme(expected, resolveTheme(preference, osDark));
        expect(root.className).toBe(expected.className);
        expect(root.style.colorScheme).toBe(expected.style.colorScheme);
      });
    }
  }
});
