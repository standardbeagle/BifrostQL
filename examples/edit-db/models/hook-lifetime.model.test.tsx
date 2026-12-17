/* eslint-disable react-hooks/rules-of-hooks, @typescript-eslint/no-explicit-any --
   Each driver's `hook` callback is rendered as a hook by renderHook, so the hooks it calls run in hook
   order; the harness reads each hook's own result shape, typed per driver only by what it calls. */
// edit-db's listener, timer and observer hooks against models/hook-lifetime.kdl: one model, one driver
// per hook. Each binds "trigger" to what its hook listens for and "armed" to whether it would answer.
import { createRef, useRef } from 'react';
import { vi } from 'vitest';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { defineHookDriver, type Kit } from '../../../tools/statewalk-react-hooks/src/index.ts';
import { element, freshDocument, installAnimationFrames, installResizeObserver, modelTest } from './support';
import { useGridKeyboard } from '../src/hooks/useGridKeyboard';
import { useFitMode } from '../src/hooks/useFitMode';
import { useRowHoverActions } from '../src/hooks/useRowHoverActions';
import { usePanelSize } from '../src/hooks/usePanelSize';
import { useDebouncedCommit } from '../src/hooks/useDebouncedCommit';
import { useColumnSizingPersistence } from '../src/hooks/useColumnSizingPersistence';
import { useMediaQuery } from '../src/hooks/useMediaQuery';
import { useGridNotice } from '../src/hooks/useGridNotice';
import { useRovingToolbar } from '../src/hooks/useRovingToolbar';
import { useRowWindow } from '../src/hooks/useRowWindow';
import { useGoToRecordShortcut } from '../src/hooks/useGoToRecordShortcut';
import { useToastClearance } from '../src/hooks/useToast';

vi.mock('react', async (importOriginal) =>
  (await import('../../../tools/statewalk-react-hooks/src/react-instrument.ts')).instrumentReact(await importOriginal()));

const model = join(dirname(fileURLToPath(import.meta.url)), 'hook-lifetime.kdl');

/** A driver for one hook. `armed` says whether the mounted hook still answers; `extraLive` counts a
 *  fake's live instances, added to the kit's leaks after unmount; `late` counts callbacks after unmount. */
function lifetime<S>(name: string, opts: {
  setup?: (kit: Kit) => S;
  hook: (setup: S) => unknown;
  trigger: (ctx: { setup: S; result: any; mounted: boolean; kit: Kit }) => void;
  armed?: (ctx: { setup: S; kit: Kit }) => boolean;
  extraLive?: (setup: S) => number;
  late?: (setup: S) => number;
  /** The hook has an effect that runs after every render by design (no deps: a latest-value ref, a
   *  tab-stop pass), which the kit's churn count cannot tell from an unstable dependency. */
  everyRenderEffect?: boolean;
}) {
  return defineHookDriver<Record<string, never>, any, S & { unmountedAt?: number }>({
    name,
    setup: (kit) => {
      freshDocument();
      localStorage.clear();
      installAnimationFrames(kit);
      return (opts.setup?.(kit) ?? {}) as S;
    },
    hook: (_p, { setup }) => opts.hook(setup),
    actions: {
      trigger: ({ setup, result, kit }) => opts.trigger({ setup, result, mounted: kit.isMounted, kit }),
    },
    observe: ({ phase, kit, setup }) => {
      const mounted = phase === 'Mounted';
      const extra = opts.extraLive?.(setup) ?? 0;
      return {
        state: phase,
        fields: {
          armed: mounted && (opts.armed ? opts.armed({ setup, kit }) : true) ? 1 : 0,
          ...(phase === 'Unmounted' ? { leaks: kit.resources().timers + kit.resources().intervals + kit.resources().listeners + kit.resources().observers + kit.resources().subscriptions + extra } : {}),
          ...(opts.everyRenderEffect ? { churn: undefined } : {}),
          ...(opts.late ? { lateUpdates: (globalThis as any).__statewalkReactTracker.lateUpdates.length + opts.late(setup) } : {}),
        },
      };
    },
  });
}

const run = (spec: ReturnType<typeof lifetime>, name: string) => modelTest(spec, { model, name });

// useGridKeyboard keeps one tab stop by watching the grid's rows with a MutationObserver.
run(
  lifetime('use-grid-keyboard', {
    setup: () => {
      const container = element('div', '<table role="grid"><tbody><tr><td tabindex="0">a</td></tr></tbody></table>');
      const ref = createRef<HTMLElement>() as { current: HTMLElement };
      ref.current = container;
      return { ref };
    },
    hook: ({ ref }) => useGridKeyboard(ref),
    everyRenderEffect: true,
    trigger: ({ setup }) => {
      setup.ref.current.querySelector('tbody')!.insertAdjacentHTML('beforeend', '<tr><td>b</td></tr>');
    },
    armed: ({ kit }) => kit.resources().observers > 0,
  }),
  'useGridKeyboard keeps watching its grid',
);

// useFitMode sizes the page to the scroll area, re-measuring on resize after a debounce and a frame.
run(
  lifetime('use-fit-mode', {
    setup: (kit) => {
      const ro = installResizeObserver(kit);
      const el = element('div');
      const ref = { current: el as HTMLDivElement };
      const state = { ro, ref, calls: 0, afterUnmount: 0, height: 300, kit };
      return { ...state, onPageSizeChange: () => (kit.isMounted ? state.calls++ : state.afterUnmount++) };
    },
    hook: (s) => useFitMode(s.ref, s.onPageSizeChange),
    trigger: ({ setup, mounted }) => {
      if (mounted) {
        setup.height += 120;
        Object.defineProperty(setup.ref.current, 'clientHeight', { configurable: true, value: setup.height });
        setup.ro.fire();
      }
    },
    armed: ({ setup }) => setup.ro.live() > 0,
    extraLive: (s) => s.ro.live(),
    late: (s) => s.afterUnmount,
  }),
  'useFitMode stops measuring at unmount',
);

// useRowHoverActions dismisses a hovered row after a delay and opens one on a long touch press.
run(
  lifetime('use-row-hover-actions', {
    setup: () => ({ row: element('div') }),
    hook: () => useRowHoverActions(),
    trigger: ({ setup, result, mounted }) => {
      if (!mounted) return;
      result.hoverRow('r1', setup.row);
      result.scheduleDismiss();
      result.startPress('r2', setup.row, { pointerType: 'touch' } as PointerEvent);
    },
  }),
  'useRowHoverActions clears its timers at unmount',
);

// usePanelSize resizes a panel by dragging its separator; the drag listens on the separator.
run(
  lifetime('use-panel-size', {
    setup: () => {
      const handle = element('div');
      Object.assign(handle, { setPointerCapture() {}, releasePointerCapture() {} });
      return { handle };
    },
    hook: () => usePanelSize({ key: 'models-panel', initial: 200, min: 100, max: 400, axis: 'x' }),
    trigger: ({ setup, result, mounted }) => {
      if (mounted) {
        result.separatorProps.onPointerDown({ button: 0, pointerId: 1, clientX: 0, clientY: 0, currentTarget: setup.handle, preventDefault() {} });
      } else {
        // The pointer keeps moving after the panel is gone.
        setup.handle.dispatchEvent(Object.assign(new Event('pointermove'), { clientX: 50, clientY: 0, pointerId: 1 }));
      }
    },
  }),
  'usePanelSize lets go of a drag at unmount',
);

// useDebouncedCommit runs the last scheduled commit after a delay, and flushes it at unmount.
run(
  lifetime('use-debounced-commit', {
    setup: () => ({ commits: 0 }),
    hook: () => useDebouncedCommit(300),
    trigger: ({ setup, result, mounted }) => {
      if (mounted) result.schedule(() => setup.commits++);
    },
  }),
  'useDebouncedCommit leaves no timer behind',
);

// useColumnSizingPersistence writes column widths to localStorage after a debounce.
run(
  lifetime('use-column-sizing-persistence', {
    hook: () => useColumnSizingPersistence('orders'),
    trigger: ({ result, mounted }) => {
      if (mounted) result.setColumnSizing((s: Record<string, number>) => ({ ...s, name: (s.name ?? 100) + 10 }));
    },
  }),
  'useColumnSizingPersistence leaves no timer behind',
);

// useMediaQuery follows a media query through useSyncExternalStore.
run(
  lifetime('use-media-query', {
    setup: (kit) => ({ media: kit.installMatchMedia(() => false), on: false }),
    hook: () => useMediaQuery('(max-width: 700px)'),
    trigger: ({ setup }) => {
      setup.on = !setup.on;
      setup.media.set('(max-width: 700px)', setup.on);
    },
  }),
  'useMediaQuery stops listening at unmount',
);

// useGridNotice shows a notice and clears it after a delay.
run(
  lifetime('use-grid-notice', {
    hook: () => useGridNotice(),
    trigger: ({ result, mounted }) => {
      if (mounted) result.announce('copied');
    },
  }),
  'useGridNotice clears its timer at unmount',
);

// useRovingToolbar keeps one tab stop in a toolbar, watching it with a MutationObserver.
run(
  lifetime('use-roving-toolbar', {
    setup: () => ({ toolbar: element('div', '<button>a</button><button>b</button>') }),
    hook: ({ toolbar }) => {
      const t = useRovingToolbar<HTMLDivElement>();
      if (!t.ref.current) (t.ref as { current: HTMLDivElement }).current = toolbar as HTMLDivElement;
      return t;
    },
    everyRenderEffect: true,
    trigger: ({ setup }) => {
      setup.toolbar.insertAdjacentHTML('beforeend', '<button>c</button>');
    },
    armed: ({ kit }) => kit.resources().observers > 0,
  }),
  'useRovingToolbar keeps watching its toolbar',
);

// useRowWindow windows a long table on scroll and resize, and renders every row to print.
run(
  lifetime('use-row-window', {
    setup: (kit) => {
      kit.installMatchMedia(() => false);
      return { body: { current: element('tbody') as HTMLElement } };
    },
    hook: ({ body }) => useRowWindow(body, 5000),
    everyRenderEffect: true,
    trigger: () => {
      window.dispatchEvent(new Event('scroll'));
      window.dispatchEvent(new Event('resize'));
    },
  }),
  'useRowWindow stops following the window at unmount',
);

// useGoToRecordShortcut opens the go-to-record prompt on Ctrl+G.
run(
  lifetime('use-go-to-record-shortcut', {
    setup: () => ({ opened: 0 }),
    hook: (s) => {
      const s2 = useRef(s).current;
      useGoToRecordShortcut(true, () => s2.opened++);
    },
    everyRenderEffect: true,
    trigger: () => {
      window.dispatchEvent(new KeyboardEvent('keydown', { key: 'g', ctrlKey: true }));
    },
  }),
  'useGoToRecordShortcut stops listening at unmount',
);

// useToastClearance keeps toasts above the pager, following it on resize.
run(
  lifetime('use-toast-clearance', {
    setup: (kit) => {
      const ro = installResizeObserver(kit);
      return { ro, pager: { current: element('div') as HTMLElement } };
    },
    hook: ({ pager }) => useToastClearance(pager),
    trigger: ({ setup }) => {
      setup.ro.fire();
      window.dispatchEvent(new Event('resize'));
    },
    armed: ({ setup }) => setup.ro.live() > 0,
    extraLive: (s) => s.ro.live(),
  }),
  'useToastClearance stops following the pager at unmount',
);
