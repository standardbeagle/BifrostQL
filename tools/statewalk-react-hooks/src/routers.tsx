/**
 * Router harnesses. The hook renders inside the router; the built-in `navigate`, `back` and `forward`
 * actions drive it; `location()` is what an observation compares with the model.
 *
 * - virtualRouter: @standardbeagle/virtual-router, or any module with the same shape (a `PathProvider`
 *   taking `path`, and a `useNavigation()` returning navigate, back, forward and path). edit-db's own
 *   router in BifrostQL has that shape too.
 * - memoryRouter: react-router's createMemoryRouter, with push, replace, back, forward and route
 *   loaders the kit can hold pending.
 *
 * The router module is passed in, so the kit depends on neither.
 */
import type { ComponentType, ReactNode } from 'react';
import type { ActionResult } from './driver.ts';

export interface RouterHarness {
  /** Wraps the hook. Built once per mount. */
  Wrapper: ComponentType<{ children: ReactNode }>;
  navigate(to: string, opts?: { replace?: boolean }): ActionResult | Promise<ActionResult>;
  back(): ActionResult | Promise<ActionResult>;
  forward(): ActionResult | Promise<ActionResult>;
  /** The current location: path, then ?query and #hash when present. */
  location(): string;
  /** The router's history, oldest first, and the index of the current entry, when it exposes them. */
  history(): { entries: readonly string[]; index: number } | undefined;
  /** Route loaders still running (react-router); 0 for a router with no loaders. */
  pending(): number;
}

/** The shape of @standardbeagle/virtual-router that the harness uses. */
export interface VirtualRouterModule {
  PathProvider: ComponentType<any>;
  useNavigation(): {
    navigate(path: string): void;
    back(count?: number): void;
    forward(count?: number): void;
    path: string;
    history: readonly string[];
    location: number;
  };
}

export interface VirtualRouterOptions {
  /** The path the provider starts at. Default '/'. */
  initial?: string;
  /** More props for PathProvider (basePath, externalPath, onChange). */
  providerProps?: Record<string, unknown>;
}

/**
 * A harness over a virtual-router-shaped module. Its history is newest-first with `location` counting
 * back from the newest entry; `history()` converts it to oldest-first. It has no replace: a
 * `navigate` with replace answers unsupported.
 */
export function virtualRouter(mod: VirtualRouterModule, opts: VirtualRouterOptions = {}): RouterHarness {
  let nav: ReturnType<VirtualRouterModule['useNavigation']> | undefined;
  const R = requireReact();
  function Capture({ children }: { children: ReactNode }) {
    nav = mod.useNavigation();
    return R.createElement(R.Fragment, null, children);
  }
  const Wrapper = ({ children }: { children: ReactNode }) =>
    R.createElement(mod.PathProvider, { path: opts.initial ?? '/', ...(opts.providerProps ?? {}) }, R.createElement(Capture, null, children));
  const need = () => {
    if (!nav) throw new Error('the router is not mounted');
    return nav;
  };
  return {
    Wrapper,
    navigate(to, o) {
      if (o?.replace) return 'unsupported';
      need().navigate(to);
    },
    back() {
      need().back();
    },
    forward() {
      need().forward();
    },
    location: () => nav?.path ?? opts.initial ?? '/',
    history() {
      if (!nav) return undefined;
      return { entries: [...nav.history].reverse(), index: nav.history.length - nav.location };
    },
    pending: () => 0,
  };
}

/** The parts of react-router the harness uses. */
export interface ReactRouterModule {
  createMemoryRouter(routes: any[], opts?: any): any;
  RouterProvider: ComponentType<any>;
}

export interface MemoryRouterOptions {
  /** Starting history. Default ['/']. */
  initialEntries?: string[];
  initialIndex?: number;
  /**
   * The route table. `hook` is the element the hook renders in; place it where the hook lives. Default:
   * one catch-all route rendering it. Route loaders made with kit.deferred are requests the scenario
   * resolves in any order.
   */
  routes?: (hook: ReactNode) => any[];
}

/** A harness over react-router's createMemoryRouter. One router per mount. */
export function memoryRouter(mod: ReactRouterModule, opts: MemoryRouterOptions = {}): RouterHarness {
  const R = requireReact();
  let router: any;
  const Slot = R.createContext<ReactNode>(null);
  function HookSlot() {
    return R.createElement(R.Fragment, null, R.useContext(Slot));
  }
  const Wrapper = ({ children }: { children: ReactNode }) => {
    const ref = R.useRef<any>(null);
    if (!ref.current) {
      const hook = R.createElement(HookSlot);
      ref.current = mod.createMemoryRouter(opts.routes ? opts.routes(hook) : [{ path: '*', element: hook }], {
        initialEntries: opts.initialEntries ?? ['/'],
        initialIndex: opts.initialIndex,
      });
      router = ref.current;
    }
    return R.createElement(Slot.Provider, { value: children }, R.createElement(mod.RouterProvider, { router: ref.current }));
  };
  const need = () => {
    if (!router) throw new Error('the router is not mounted');
    return router;
  };
  return {
    Wrapper,
    navigate: (to, o) => void need().navigate(to, { replace: !!o?.replace }),
    back: () => void need().navigate(-1),
    forward: () => void need().navigate(1),
    location() {
      const l = router?.state.location;
      return l ? `${l.pathname}${l.search}${l.hash}` : (opts.initialEntries ?? ['/'])[opts.initialIndex ?? 0];
    },
    history: () => undefined,
    pending: () => (router && router.state.navigation.state !== 'idle' ? 1 : 0),
  };
}

let cachedReact: typeof import('react') | undefined;
/** The real React, loaded once by the session before any harness renders. */
export function setReact(r: typeof import('react')): void {
  cachedReact = r;
}
function requireReact(): typeof import('react') {
  if (!cachedReact) throw new Error('statewalk react-hooks: React is not loaded yet (call harnesses from spec.router)');
  return cachedReact;
}
