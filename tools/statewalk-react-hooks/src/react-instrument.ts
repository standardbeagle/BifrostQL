/**
 * React instrumentation. React 18 removed the "state update on an unmounted component" warning, so a
 * late update is invisible from outside. The kit sees it by wrapping the hooks the code under test
 * imports from 'react':
 *
 *   vi.mock('react', async (importOriginal) =>
 *     (await import('<kit>/src/react-instrument')).instrumentReact(await importOriginal()));
 *
 * - useState and useReducer return a setter that records any call made after the harness unmounted;
 * - useEffect, useLayoutEffect and useInsertionEffect count each effect run and its cleanup, and record
 *   a cleanup that runs twice for one run.
 *
 * Only modules Vitest transforms see the mock (the project's own source). React itself, and libraries
 * loaded from node_modules, keep the real hooks, so their internals never count as the hook's.
 */

export interface LateUpdate {
  /** The stack of the setter call, for the report. */
  stack: string;
}

export interface ReactTracker {
  phase: 'idle' | 'mounted' | 'unmounted';
  lateUpdates: LateUpdate[];
  effectRuns: number;
  /** Runs of effects that declare a dependency array: the ones a re-render with equal props must not re-run. */
  keyedEffectRuns: number;
  effectCleanups: number;
  cleanupFaults: number;
  /** Runs whose cleanup has not run, by run id. */
  open: Set<number>;
  nextRun: number;
  /** True once instrumentReact has run in this realm: the report says so when it has not. */
  installed: boolean;
}

const KEY = '__statewalkReactTracker';

export function tracker(): ReactTracker {
  const g = globalThis as any;
  if (!g[KEY]) {
    g[KEY] = {
      phase: 'idle',
      lateUpdates: [],
      effectRuns: 0,
      keyedEffectRuns: 0,
      effectCleanups: 0,
      cleanupFaults: 0,
      open: new Set<number>(),
      nextRun: 1,
      installed: false,
    } satisfies ReactTracker;
  }
  return g[KEY];
}

export function resetTracker(): void {
  const t = tracker();
  t.phase = 'idle';
  t.lateUpdates = [];
  t.effectRuns = 0;
  t.keyedEffectRuns = 0;
  t.effectCleanups = 0;
  t.cleanupFaults = 0;
  t.open = new Set();
  t.nextRun = 1;
}

const setters = new WeakMap<Function, Function>();

function wrapSetter<F extends Function>(set: F): F {
  let w = setters.get(set);
  if (!w) {
    w = function (this: unknown, ...args: unknown[]) {
      const t = tracker();
      if (t.phase === 'unmounted') t.lateUpdates.push({ stack: new Error('state update after unmount').stack ?? '' });
      return set.apply(this, args);
    };
    setters.set(set, w);
  }
  return w as F;
}

function wrapEffect(real: Function): Function {
  return function useTrackedEffect(create: () => unknown, deps?: unknown[]) {
    return real(() => {
      const t = tracker();
      const run = t.nextRun++;
      t.effectRuns++;
      if (deps !== undefined) t.keyedEffectRuns++;
      t.open.add(run);
      const cleanup = create();
      return () => {
        const tt = tracker();
        if (!tt.open.delete(run)) tt.cleanupFaults++;
        else tt.effectCleanups++;
        if (typeof cleanup === 'function') cleanup();
      };
    }, deps);
  };
}

/** Returns the 'react' module with tracked hooks. Pass it the real module from vi.mock's importOriginal. */
export function instrumentReact<T>(actual: T): T {
  const R = actual as any;
  const base = R.default ?? R;
  tracker().installed = true;
  const wrapped = {
    useState(init: unknown) {
      const pair = base.useState(init);
      return [pair[0], wrapSetter(pair[1])];
    },
    useReducer(reducer: unknown, arg: unknown, init?: unknown) {
      const pair = init === undefined ? base.useReducer(reducer, arg) : base.useReducer(reducer, arg, init);
      return [pair[0], wrapSetter(pair[1])];
    },
    useEffect: wrapEffect(base.useEffect),
    useLayoutEffect: wrapEffect(base.useLayoutEffect),
    useInsertionEffect: base.useInsertionEffect ? wrapEffect(base.useInsertionEffect) : undefined,
  };
  return { ...R, ...wrapped, default: { ...base, ...wrapped } } as T;
}
