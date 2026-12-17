// @vitest-environment jsdom
// The UI's listener, timer and store hooks against models/hook-lifetime.kdl: one model, one driver per
// hook, binding "trigger" to what that hook listens for.
import { vi } from 'vitest';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { defineHookDriver, hookModel, type Kit } from '../../../../tools/statewalk-react-hooks/src/index.ts';
import { element, freshDocument } from './support';
import { useLongUnfocused } from '../src/dba/monitor/MonitorView';
import { useSchemaGeneration, useSchemaReloaded, useSchemaScopedFetcher, SCHEMA_RELOADED_EVENT } from '../src/lib/schema-reload';
import { useResolvedTheme, useThemePreference } from '../src/hooks/useTheme';
import { themeStore } from '../src/lib/theme';
import { useDebounced } from '../src/search/GlobalSearch';
import { usePaneReturn } from '../src/PaneDeck';
import { usePanelSize } from '../src/hooks/usePanelSize';
import { useDialogs } from '../src/lib/dialogs';
import { useTransport } from '../src/hooks/useTransport';

const transports = vi.hoisted(() => ({ open: 0 }));
vi.mock('../src/lib/transport', async (orig) => ({
  ...(await orig<object>()),
  createTransport: () => {
    transports.open++;
    let closed = false;
    return { connected: true, close: () => { if (!closed) { closed = true; transports.open--; } }, execute: () => Promise.resolve({}) };
  },
}));

vi.mock('react', async (importOriginal) =>
  (await import('../../../../tools/statewalk-react-hooks/src/react-instrument.ts')).instrumentReact(await importOriginal()));

const model = join(dirname(fileURLToPath(import.meta.url)), 'hook-lifetime.kdl');

function lifetime<S>(name: string, opts: {
  setup?: (kit: Kit) => S;
  hook: (setup: S, props: { n: number }) => unknown;
  trigger: (ctx: { setup: S; result: any; mounted: boolean; kit: Kit; rerender: (p: { n: number }) => Promise<void>; props: { n: number } | undefined }) => void | Promise<void>;
  everyRenderEffect?: boolean;
  /** Something the hook holds that the kit cannot see (an unsettled promise), counted as a leak after unmount. */
  extraLive?: (setup: S) => number;
}) {
  return defineHookDriver<{ n: number }, any, S>({
    name,
    setup: (kit) => {
      freshDocument();
      localStorage.clear();
      return (opts.setup?.(kit) ?? {}) as S;
    },
    props: () => ({ n: 0 }),
    hook: (props, { setup }) => opts.hook(setup, props),
    actions: {
      trigger: ({ setup, result, kit, rerender, props }) => opts.trigger({ setup, result, mounted: kit.isMounted, kit, rerender, props }),
    },
    observe: ({ phase, kit, setup }) => {
      const r = kit.resources();
      return {
        state: phase,
        fields: {
          armed: phase === 'Mounted' ? 1 : 0,
          ...(opts.everyRenderEffect ? { churn: undefined } : {}),
          ...(phase === 'Unmounted' && opts.extraLive ? { leaks: r.timers + r.intervals + r.listeners + r.observers + r.subscriptions + opts.extraLive(setup) } : {}),
        },
      };
    },
  });
}
const run = (spec: ReturnType<typeof lifetime>, name: string) => hookModel(spec, { model, name });

run(lifetime('use-long-unfocused', {
  hook: () => useLongUnfocused(),
  trigger: () => { window.dispatchEvent(new Event('blur')); },
}), 'useLongUnfocused clears its timer and listeners at unmount');

run(lifetime('use-schema-reloaded', {
  setup: () => ({ heard: 0 }),
  hook: (s) => useSchemaReloaded(() => { s.heard++; }),
  trigger: () => { window.dispatchEvent(new CustomEvent(SCHEMA_RELOADED_EVENT, { detail: { tables: 1 } })); },
  everyRenderEffect: true,
}), 'useSchemaReloaded stops listening at unmount');

run(lifetime('use-schema-generation', {
  hook: () => useSchemaGeneration(),
  trigger: () => { window.dispatchEvent(new CustomEvent(SCHEMA_RELOADED_EVENT, { detail: { tables: 1 } })); },
}), 'useSchemaGeneration stops listening at unmount');

run(lifetime('use-schema-scoped-fetcher', {
  setup: () => ({ fetcher: { query: () => Promise.resolve({}) } }),
  hook: (s) => useSchemaScopedFetcher(s.fetcher as never),
  trigger: () => { window.dispatchEvent(new CustomEvent(SCHEMA_RELOADED_EVENT, { detail: { tables: 1 } })); },
}), 'useSchemaScopedFetcher stops listening at unmount');

run(lifetime('use-theme-preference', {
  setup: () => ({ dark: false }),
  hook: () => useThemePreference(),
  trigger: ({ setup }) => { setup.dark = !setup.dark; themeStore.setPreference(setup.dark ? 'dark' : 'light'); },
}), 'useThemePreference unsubscribes at unmount');

run(lifetime('use-resolved-theme', {
  setup: () => ({ dark: false }),
  hook: () => useResolvedTheme(),
  trigger: ({ setup }) => { setup.dark = !setup.dark; themeStore.setPreference(setup.dark ? 'dark' : 'light'); },
}), 'useResolvedTheme unsubscribes at unmount');

run(lifetime('use-debounced', {
  hook: (_s, props) => useDebounced(props.n, 300),
  trigger: async ({ mounted, rerender, props }) => { if (mounted) await rerender({ n: (props?.n ?? 0) + 1 }); },
}), 'useDebounced clears its timer at unmount');

run(lifetime('use-pane-return', {
  setup: () => ({ returned: 0 }),
  hook: (s) => usePaneReturn(() => { s.returned++; }),
  trigger: () => {},
  everyRenderEffect: true,
}), 'usePaneReturn holds nothing after unmount');

run(lifetime('use-panel-size-ui', {
  setup: () => {
    const handle = element('div');
    Object.assign(handle, { setPointerCapture() {}, releasePointerCapture() {} });
    return { handle };
  },
  hook: () => usePanelSize({ key: 'models-panel', initial: 200, min: 100, max: 400, axis: 'x' }),
  trigger: ({ setup, result, mounted }) => {
    if (mounted) result.separatorProps.onPointerDown({ button: 0, pointerId: 1, clientX: 0, clientY: 0, currentTarget: setup.handle, preventDefault() {} });
    else setup.handle.dispatchEvent(Object.assign(new Event('pointermove'), { clientX: 50, clientY: 0, pointerId: 1 }));
  },
}), 'usePanelSize (UI) lets go of a drag at unmount');

// useDialogs: a confirm's promise is its caller's await; one never settled holds that caller forever.
run(lifetime('use-dialogs', {
  setup: () => ({ unsettled: 0 }),
  hook: () => useDialogs(),
  trigger: ({ setup, result, mounted }) => {
    if (!mounted) return;
    setup.unsettled++;
    void result.confirm({ title: 'Drop the table?', description: '' }).then(() => { setup.unsettled--; });
  },
  extraLive: (s) => s.unsettled,
}), 'useDialogs answers every open dialog by unmount');

// useTransport opens the query transport for the mode, and closes it when the mode changes or it unmounts.
run(lifetime('use-transport', {
  setup: () => { transports.open = 0; return {}; },
  hook: () => useTransport('/graphql', '/bifrost-ws'),
  trigger: ({ result, mounted }) => { if (mounted) result.toggleTransport(); },
  extraLive: () => transports.open,
}), 'useTransport closes every transport it opened');
