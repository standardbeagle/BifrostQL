/**
 * The statewalk driver for a React hook: one session per scenario, answering the JSON-lines protocol
 * (hello, reset, perform, advance, observe, bye) by rendering the hook with renderHook and driving it.
 */
import type { ComponentType, ReactNode } from 'react';
import { vi } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { ResourceTracker, type OwnCode, type ResourceCounts } from './resources.ts';
import { Requests, createEmitter, createStore, type DeferredOptions, type Emitter, type Request, type Store } from './requests.ts';
import { resetTracker, tracker } from './react-instrument.ts';
import { setReact, type RouterHarness } from './routers.tsx';

const realSetImmediate: (fn: () => void) => unknown =
  (globalThis as any).setImmediate?.bind(globalThis) ?? ((fn: () => void) => Promise.resolve().then(fn));

// Captured at load, before any scenario fakes the timers.
const realSetTimeout: (fn: () => void, ms: number) => unknown = globalThis.setTimeout.bind(globalThis);

type ReactModule = typeof import('react');
let realReact: ReactModule | undefined;
/** The unmocked React: the kit's own components must never count as the hook's effects. */
export async function react(): Promise<ReactModule> {
  if (!realReact) {
    const mod: any = await vi.importActual('react');
    realReact = (mod.default ?? mod) as ReactModule;
    setReact(realReact);
  }
  return realReact;
}

/** Everything the kit gives a spec for one scenario. Fresh on every reset. */
export interface Kit {
  /** Every deferred request the hook started, in start order. */
  readonly requests: Requests;
  /** A promise-returning stand-in: each call is request N. */
  deferred<A extends unknown[] = unknown[], R = unknown>(label: string, opts?: DeferredOptions): (...args: A) => Promise<R>;
  /** Replaces globalThis.fetch with a deferred fetch for this scenario. */
  installFetch(opts?: Omit<DeferredOptions, 'signal' | 'wrap'> & { status?: (req: Request) => number }): void;
  /** A counted pub/sub channel. Named channels are shared within a scenario. */
  emitter<T = unknown>(name?: string): Emitter<T>;
  /** A counted external store for useSyncExternalStore. */
  store<T>(initial: T, name?: string): Store<T>;
  /** `window.matchMedia` answering from a set of matching queries, with counted change listeners. */
  installMatchMedia(matches?: (query: string) => boolean): { set(query: string, matches: boolean): void };
  /** Sets obj[key] for this scenario; the next reset puts it back. */
  stub<T extends object, K extends keyof T>(obj: T, key: K, value: T[K]): void;
  /** Counts of live resources the code under test created. */
  resources(): ResourceCounts;
  /** A component that counts its commits and live mounts by name (see `renders` and `mounted`). */
  readonly Probe: ComponentType<{ name: string; children?: ReactNode }>;
  /** How many times a Probe of that name has committed (rendered to the screen) this scenario. */
  renders(name: string): number;
  /** How many Probes of that name are mounted now. */
  mounted(name: string): number;
  /** The router harness, when the spec declares one. */
  readonly router: RouterHarness | undefined;
  /** True between mount and unmount. */
  readonly isMounted: boolean;
  /** The step counter: the number of performs and advances so far this scenario. */
  readonly step: number;
}

/** What an action handler answers. Nothing means done. */
export type ActionResult =
  | void
  | undefined
  | 'unsupported'
  | { refused: string; uncoded?: boolean }
  | { fields: Record<string, unknown> };

export interface ActionContext<P, R, S> {
  kit: Kit;
  setup: S;
  /** The hook's current props (undefined before mount). */
  props: P | undefined;
  /** The hook's latest return value (undefined before mount). */
  result: R | undefined;
  /** The scenario's parameters for this action. */
  args: Record<string, unknown>;
  machine: string;
  instance: string;
  actor: string;
  role: string;
  rerender(props: P): Promise<void>;
}

export interface Observation {
  state: string;
  fields?: Record<string, unknown>;
  /** The request whose data the hook shows now (its n), for the `stale` lifetime field. */
  shown?: number | null;
}

export interface ObserveContext<P, R, S> {
  kit: Kit;
  setup: S;
  props: P | undefined;
  result: R | undefined;
  instance: string;
  machine: string;
  /** None before mount, Mounted, Unmounted, or Crashed after a render error. */
  phase: 'None' | 'Mounted' | 'Unmounted' | 'Crashed';
  /** The error a render threw, when phase is Crashed. */
  error: unknown;
}

export interface HookDriverSpec<P = any, R = any, S = any> {
  /** The driver's name in statewalk's report. */
  name: string;
  /** Runs at every reset, after fake timers and tracking are installed. Its return is `setup` everywhere. */
  setup?(kit: Kit): S | Promise<S>;
  /** Calls the hook. Runs inside the harness component on every render. */
  hook(props: P, ctx: { kit: Kit; setup: S }): R;
  /** Maps mount and rerender parameters to props. Default: rerender merges the args into the props. */
  props?(args: Record<string, unknown>, previous: P | undefined, ctx: { kit: Kit; setup: S }): P;
  /** Providers the hook needs (a QueryClientProvider, a context). Built per mount. With a `router` they wrap the router, so every
   *  element its route table renders, the hook's and any page beside it, is inside them. */
  wrapper?(ctx: { kit: Kit; setup: S }): ComponentType<{ children: ReactNode }>;
  /** A router harness (virtualRouter, memoryRouter): the hook renders inside it, and the built-in
   *  navigate, back and forward actions drive it. */
  router?(ctx: { kit: Kit; setup: S }): RouterHarness;
  /** Actions beyond the built-ins, or overriding one. Each runs inside act(). */
  actions?: Record<string, (ctx: ActionContext<P, R, S>) => ActionResult | Promise<ActionResult>>;
  /** How each machine's instances look. A function serves the hook machine; a record maps machine
   *  names. The request machine is the kit's own unless named here. */
  observe?: ((ctx: ObserveContext<P, R, S>) => Observation) | Record<string, (ctx: ObserveContext<P, R, S>) => Observation>;
  /** The model's machine for the hook. Default 'Hook'. Lifetime fields are added to its observations. */
  hookMachine?: string;
  /** The model's machine whose instance rN is request N. Default 'Request'. */
  requestMachine?: string;
  /** Fake timers for the scenario (default on). Pass options to choose what is faked. */
  fakeTimers?: boolean | Parameters<typeof vi.useFakeTimers>[0];
  /** Always mount in StrictMode (the `mount_strict` action does it for one mount). */
  strict?: boolean;
  /** Decides which source files are the code under test, for resource attribution. */
  ownCode?: OwnCode;
  /** Named instants for `clock to="name"`, in ms from the current fake time. */
  clock?: Record<string, number>;
}

/** Declares a driver spec. Identity function, for types. */
export function defineHookDriver<P = any, R = any, S = any>(spec: HookDriverSpec<P, R, S>): HookDriverSpec<P, R, S> {
  return spec;
}

/** One protocol request, as statewalk sends it. */
export interface ProtocolRequest {
  id?: number;
  op: 'hello' | 'reset' | 'perform' | 'advance' | 'observe' | 'bye';
  fixture?: string;
  machine?: string;
  action?: string;
  instance?: string;
  actor?: string;
  role?: string;
  args?: Record<string, unknown>;
  expect?: string;
  clockBy?: string;
  clockTo?: string;
}

export type ProtocolReply = Record<string, unknown> & { result: string };

/** ISO 8601 duration (P1DT2H3M4.5S) in milliseconds. */
export function durationMs(iso: string): number {
  const m = iso.match(/^P(?:(\d+(?:\.\d+)?)D)?(?:T(?:(\d+(?:\.\d+)?)H)?(?:(\d+(?:\.\d+)?)M)?(?:(\d+(?:\.\d+)?)S)?)?$/);
  if (!m) throw new Error(`not an ISO 8601 duration: ${iso}`);
  const [, d, h, mi, s] = m.map((x) => (x ? Number(x) : 0));
  return (((d * 24 + h) * 60 + mi) * 60 + s) * 1000;
}

function requestNumber(instance: string): number | undefined {
  const m = instance.match(/(\d+)$/);
  return m ? Number(m[1]) : undefined;
}

const REQUEST_STATE: Record<string, string> = {
  pending: 'Pending',
  resolved: 'Resolved',
  rejected: 'Rejected',
  aborted: 'Aborted',
};

/** Drives one spec. `handle` answers one protocol request; `close` tears the last scenario down. */
export class HookSession<P = any, R = any, S = any> {
  private resources: ResourceTracker | undefined;
  private undo: Array<() => void> = [];
  private kit: Kit | undefined;
  private setup: S | undefined;
  private harness: { rerender(p: P): void; unmount(): void; result: { current: R } } | undefined;
  private props: P | undefined;
  private phase: ObserveContext<P, R, S>['phase'] = 'None';
  private error: unknown;
  private churn = 0;
  private stepCount = 0;
  /** Calls of the hook: how a settle round sees that a render happened. */
  private hookCalls = 0;
  private emitters = new Map<string, Emitter<any>>();
  private renderCounts = new Map<string, number>();
  private mountCounts = new Map<string, number>();
  private router: RouterHarness | undefined;

  constructor(private readonly spec: HookDriverSpec<P, R, S>) {}

  private get hookMachine(): string {
    return this.spec.hookMachine ?? 'Hook';
  }

  private get requestMachine(): string {
    return this.spec.requestMachine ?? 'Request';
  }

  async handle(req: ProtocolRequest): Promise<ProtocolReply> {
    try {
      switch (req.op) {
        case 'hello':
          return { result: 'ok', driver: this.spec.name, adapters: ['hooks'], capabilities: ['clock'] };
        case 'reset':
          await this.reset();
          return { result: 'ok' };
        case 'perform':
          this.stepCount++;
          return await this.perform(req);
        case 'advance':
          this.stepCount++;
          return await this.advance(req);
        case 'observe':
          return this.observe(req.machine ?? this.hookMachine, req.instance ?? '');
        case 'bye':
          await this.close();
          return { result: 'ok' };
        default:
          return { result: 'unsupported', message: `op ${(req as ProtocolRequest).op}` };
      }
    } catch (fault) {
      const f = fault as Error;
      return { result: 'fault', message: `${f?.name ?? 'Error'}: ${f?.message ?? String(fault)}\n${f?.stack ?? ''}` };
    }
  }

  /** Unmounts, restores every patch and the real timers. */
  async close(): Promise<void> {
    if (this.harness && this.phase === 'Mounted') {
      try {
        await act(async () => this.harness!.unmount());
      } catch {
        /* a crashed tree may refuse to unmount: it is going away either way */
      }
    }
    this.harness = undefined;
    while (this.undo.length) this.undo.pop()!();
    this.resources?.restore();
    this.resources = undefined;
    vi.useRealTimers();
  }

  private async reset(): Promise<void> {
    await this.close();
    resetTracker();
    this.props = undefined;
    this.phase = 'None';
    this.error = undefined;
    this.churn = 0;
    this.stepCount = 0;
    this.emitters = new Map();
    this.renderCounts = new Map();
    this.mountCounts = new Map();
    if (this.spec.fakeTimers !== false) {
      vi.useFakeTimers(typeof this.spec.fakeTimers === 'object' ? this.spec.fakeTimers : undefined);
    }
    this.resources = new ResourceTracker(this.spec.ownCode);
    this.resources.install();
    this.kit = await this.makeKit();
    this.setup = this.spec.setup ? await this.spec.setup(this.kit) : (undefined as S);
    this.router = this.spec.router?.({ kit: this.kit, setup: this.setup as S });
  }

  private async makeKit(): Promise<Kit> {
    const R = await react();
    const requests = new Requests(() => session.stepCount);
    const resources = this.resources!;
    const count = (d: 1 | -1) => resources.subscribed(d);
    const undo = this.undo;
    const session = this;
    const stub = <T extends object, K extends keyof T>(obj: T, key: K, value: T[K]) => {
      const had = Object.prototype.hasOwnProperty.call(obj, key);
      const old = obj[key];
      obj[key] = value;
      undo.push(() => {
        if (had) obj[key] = old;
        else delete obj[key];
      });
    };
    const Probe: ComponentType<{ name: string; children?: ReactNode }> = ({ name, children }) => {
      R.useLayoutEffect(() => {
        session.renderCounts.set(name, (session.renderCounts.get(name) ?? 0) + 1);
      });
      R.useLayoutEffect(() => {
        session.mountCounts.set(name, (session.mountCounts.get(name) ?? 0) + 1);
        return () => {
          session.mountCounts.set(name, (session.mountCounts.get(name) ?? 1) - 1);
        };
      }, [name]);
      return R.createElement(R.Fragment, null, children);
    };
    return {
      requests,
      deferred: (label, opts) => requests.deferred(label, opts),
      installFetch: (opts) => stub(globalThis as any, 'fetch', requests.fetch(opts)),
      emitter: <T,>(name = 'default') => {
        let e = session.emitters.get(name);
        if (!e) {
          e = createEmitter<T>(count);
          session.emitters.set(name, e);
        }
        return e as Emitter<T>;
      },
      store: <T,>(initial: T) => createStore(initial, count),
      installMatchMedia: (matches = () => false) => {
        const state = new Map<string, boolean>();
        const lists = new Map<string, Set<EventTarget & { matches: boolean }>>();
        const mm = (query: string) => {
          if (!state.has(query)) state.set(query, matches(query));
          const list = Object.assign(new EventTarget(), {
            media: query,
            onchange: null,
            get matches() {
              return state.get(query)!;
            },
            addListener(this: EventTarget, fn: EventListener) {
              this.addEventListener('change', fn);
            },
            removeListener(this: EventTarget, fn: EventListener) {
              this.removeEventListener('change', fn);
            },
          });
          const set = lists.get(query) ?? new Set();
          set.add(list as any);
          lists.set(query, set);
          return list;
        };
        stub(globalThis as any, 'matchMedia', mm);
        if (typeof window !== 'undefined' && window !== (globalThis as any)) stub(window as any, 'matchMedia', mm);
        return {
          set(query: string, value: boolean) {
            state.set(query, value);
            for (const l of lists.get(query) ?? []) {
              const ev = Object.assign(new Event('change'), { matches: value, media: query });
              l.dispatchEvent(ev);
            }
          },
        };
      },
      stub,
      resources: () => resources.counts(),
      Probe,
      renders: (name) => session.renderCounts.get(name) ?? 0,
      mounted: (name) => session.mountCounts.get(name) ?? 0,
      get router() {
        return session.router;
      },
      get isMounted() {
        return session.phase === 'Mounted';
      },
      get step() {
        return session.stepCount;
      },
    };
  }

  /** Lets promise chains, React's act queue and zero-delay timers settle. */
  private async drain(): Promise<void> {
    for (let i = 0; i < 6; i++) {
      await new Promise<void>((r) => realSetImmediate(r));
      if (vi.isFakeTimers()) vi.advanceTimersByTime(0);
    }
    // A zero-delay timer on real timers (TanStack Query tells its observers on one) fires after the immediates above.
    if (!vi.isFakeTimers()) await new Promise<void>((r) => realSetTimeout(r, 0));
  }

  /** What a settle round compares: renders, requests started and timers due. */
  private progress(): string {
    return `${this.hookCalls}/${this.kit?.requests.all().length ?? 0}/${vi.isFakeTimers() ? vi.getTimerCount() : 0}`;
  }

  private async inAct<T>(fn: () => T | Promise<T>): Promise<T> {
    let out!: T;
    await act(async () => {
      out = await fn();
      await this.drain();
    });
    // An update made inside act renders when act ends, and that render's effects can start more work: a read's answer renders,
    // its effect starts a write. Keep going until two rounds in a row change nothing, so the step's consequences land in it.
    for (let quiet = 0, round = 0; quiet < 2 && round < 20; round++) {
      const before = this.progress();
      await act(async () => {
        await this.drain();
      });
      quiet = this.progress() === before ? quiet + 1 : 0;
    }
    return out;
  }

  private async mount(props: P, strict: boolean): Promise<void> {
    const R = await react();
    const kit = this.kit!;
    const setup = this.setup as S;
    const session = this;
    const Inner = this.spec.wrapper?.({ kit, setup });
    const routerWrapper = this.router?.Wrapper;
    class Boundary extends R.Component<{ children: ReactNode }, { failed: boolean }> {
      state = { failed: false };
      static getDerivedStateFromError() {
        return { failed: true };
      }
      componentDidCatch(error: unknown) {
        session.error = error;
        session.phase = 'Crashed';
      }
      render() {
        return this.state.failed ? null : this.props.children;
      }
    }
    const Wrapper = ({ children }: { children: ReactNode }) => {
      let tree: ReactNode = R.createElement(Boundary, null, children);
      // The providers wrap the router, so a page its route table renders beside the hook has them too. A provider that needs the
      // router's context belongs in the route table, around the hook.
      if (routerWrapper) tree = R.createElement(routerWrapper, null, tree);
      if (Inner) tree = R.createElement(Inner, null, tree);
      if (strict) tree = R.createElement(R.StrictMode, null, tree);
      return tree as any;
    };
    // React logs caught render errors; the model judges them, so keep the log quiet.
    const onError = console.error;
    this.undo.push(() => (console.error = onError));
    console.error = (...a: unknown[]) => {
      if (session.phase === 'Crashed') return;
      onError(...a);
    };
    this.props = props;
    await this.inAct(() => {
      this.harness = renderHook((p: P) => {
        this.hookCalls++;
        return this.spec.hook(p, { kit, setup });
      }, { initialProps: props, wrapper: Wrapper }) as any;
    });
    if (this.phase !== 'Crashed') this.phase = 'Mounted';
    tracker().phase = 'mounted';
  }

  private async perform(req: ProtocolRequest): Promise<ProtocolReply> {
    const action = req.action ?? '';
    const args = req.args ?? {};
    const machine = req.machine ?? this.hookMachine;
    const instance = req.instance ?? '';
    const custom = this.spec.actions?.[action];
    const ctx = (): ActionContext<P, R, S> => ({
      kit: this.kit!,
      setup: this.setup as S,
      props: this.props,
      result: this.harness?.result.current,
      args,
      machine,
      instance,
      actor: req.actor ?? '',
      role: req.role ?? '',
      rerender: async (p: P) => {
        this.props = p;
        this.harness!.rerender(p);
      },
    });
    if (custom) {
      if (this.phase === 'Crashed') return { result: 'unsupported', message: 'the hook crashed' };
      const r = await this.inAct(() => custom(ctx()));
      return this.reply(r);
    }
    const kit = this.kit!;
    const setup = this.setup as S;
    switch (action) {
      case 'mount':
      case 'mount_strict': {
        if (this.phase === 'Mounted') return { result: 'unsupported', message: 'already mounted' };
        if (this.phase === 'Unmounted') {
          // A remount is a new component instance: late updates from the old one still count.
          tracker().phase = 'mounted';
        }
        const props = this.spec.props ? this.spec.props(args, undefined, { kit, setup }) : (args as P);
        await this.mount(props, action === 'mount_strict' || args.strict === true || !!this.spec.strict);
        return { result: 'done' };
      }
      case 'rerender':
      case 'rerender_same': {
        if (this.phase !== 'Mounted') return { result: 'unsupported', message: `cannot ${action} while ${this.phase}` };
        const same = action === 'rerender_same';
        const props = same
          ? (Array.isArray(this.props) ? [...(this.props as any)] : { ...(this.props as any) }) as P
          : this.spec.props
            ? this.spec.props(args, this.props, { kit, setup })
            : ({ ...(this.props as any), ...args } as P);
        const before = tracker().keyedEffectRuns;
        this.props = props;
        await this.inAct(() => this.harness!.rerender(props));
        if (same) this.churn += tracker().keyedEffectRuns - before;
        return { result: 'done' };
      }
      case 'unmount': {
        if (this.phase !== 'Mounted' && this.phase !== 'Crashed') return { result: 'unsupported', message: `cannot unmount while ${this.phase}` };
        await this.inAct(() => this.harness!.unmount());
        this.phase = 'Unmounted';
        tracker().phase = 'unmounted';
        await this.inAct(() => undefined);
        return { result: 'done' };
      }
      case 'resolve':
      case 'reject':
      case 'abort': {
        const n = requestNumber(instance) ?? Number(args.n);
        if (!n) return { result: 'unsupported', message: `no request number in ${instance}` };
        const ok = await this.inAct(() =>
          action === 'resolve' ? kit.requests.resolve(n, args.value) : action === 'reject' ? kit.requests.reject(n, args.error) : kit.requests.abort(n),
        );
        return ok ? { result: 'done' } : { result: 'unsupported', message: `request ${n} is not pending` };
      }
      case 'tick': {
        const ms = Number(args.ms ?? 0);
        await this.inAct(() => vi.advanceTimersByTime(ms));
        return { result: 'done' };
      }
      case 'emit': {
        const name = String(args.channel ?? 'default');
        await this.inAct(() => kit.emitter(name).emit(args.value));
        return { result: 'done' };
      }
      case 'navigate':
      case 'back':
      case 'forward': {
        const router = this.router;
        if (!router) return { result: 'unsupported', message: 'the spec declares no router' };
        const r = await this.inAct(() =>
          action === 'navigate'
            ? router.navigate(String(args.to ?? args.path ?? '/'), { replace: args.replace === true || args.replace === 'true' })
            : action === 'back'
              ? router.back()
              : router.forward(),
        );
        return this.reply(r);
      }
      default:
        return { result: 'unsupported', message: `no binding for action ${action}` };
    }
  }

  private async advance(req: ProtocolRequest): Promise<ProtocolReply> {
    let ms: number | undefined;
    if (req.clockBy) ms = durationMs(req.clockBy);
    else if (req.clockTo) ms = this.spec.clock?.[req.clockTo];
    if (ms === undefined) {
      // An environment action with a bare clock: let every pending timer run.
      await this.inAct(() => vi.runOnlyPendingTimers());
      return { result: 'done' };
    }
    const custom = this.spec.actions?.[req.action ?? ''];
    if (custom) return this.perform({ ...req, op: 'perform', args: { ...(req.args ?? {}), ms } });
    await this.inAct(() => vi.advanceTimersByTime(ms!));
    return { result: 'done' };
  }

  private reply(r: ActionResult | 'unsupported' | unknown): ProtocolReply {
    if (r === 'unsupported') return { result: 'unsupported' };
    if (r && typeof r === 'object' && 'refused' in r) {
      const x = r as { refused: string; uncoded?: boolean };
      return { result: 'refused', code: x.refused, uncoded: !!x.uncoded };
    }
    if (r && typeof r === 'object' && 'fields' in r) return { result: 'done', fields: (r as { fields: Record<string, unknown> }).fields };
    return { result: 'done' };
  }

  private observe(machine: string, instance: string): ProtocolReply {
    if (machine === this.requestMachine && !(typeof this.spec.observe === 'object' && this.spec.observe[machine])) {
      const n = requestNumber(instance);
      const req = n ? this.kit?.requests.get(n) : undefined;
      if (!req) return { result: 'ok', state: 'None', fields: {} };
      return { result: 'ok', state: REQUEST_STATE[req.status], fields: { abortedByHook: req.abortedByHook ? 1 : 0 } };
    }
    const octx: ObserveContext<P, R, S> = {
      kit: this.kit!,
      setup: this.setup as S,
      props: this.props,
      result: this.harness?.result.current,
      instance,
      machine,
      phase: this.phase,
      error: this.error,
    };
    const fn = typeof this.spec.observe === 'function' ? (machine === this.hookMachine ? this.spec.observe : undefined) : this.spec.observe?.[machine];
    const obs: Observation = fn ? fn(octx) : { state: this.phase };
    const fields: Record<string, unknown> = { ...(obs.fields ?? {}) };
    if (machine === this.hookMachine) Object.assign(fields, this.lifetimeFields(obs.shown), obs.fields ?? {});
    return { result: 'ok', state: obs.state, fields };
  }

  /**
   * The generic lifetime observations, added to every observation of the hook machine. A model
   * declares the ones it checks as int fields that start at 0 and that no action changes, so any
   * nonzero value fails the step that caused it:
   *
   *   lateUpdates   setState or dispatch after unmount
   *   leaks         live timers, listeners, observers and subscriptions after unmount (0 while mounted)
   *   duplicateListeners  a (target, event) with two of the hook's listeners: a missed cleanup, or a
   *                       StrictMode remount that subscribed twice
   *   stale         the shown result is from a request older than one that has since resolved
   *   cleanupFaults a cleanup that ran twice for one effect run
   *   churn         runs of effects with a dependency array caused by re-rendering with equal props
   *                 (unstable dependencies); an effect with no array runs every render by design
   *   renderErrors  1 when a render threw
   *
   * and the raw counts liveTimers, liveListeners, liveObservers, liveSubscriptions, inFlight,
   * effectRuns, effectCleanups.
   */
  private lifetimeFields(shown: number | null | undefined): Record<string, number> {
    const t = tracker();
    const c = this.resources?.counts() ?? { timers: 0, intervals: 0, listeners: 0, duplicateListeners: 0, observers: 0, subscriptions: 0 };
    const unmounted = this.phase === 'Unmounted';
    const live = c.timers + c.intervals + c.listeners + c.observers + c.subscriptions;
    let stale = 0;
    if (typeof shown === 'number' && shown > 0) {
      stale = this.kit!.requests.all().some((r) => r.n > shown && r.status === 'resolved' && !r.abortedByHook) ? 1 : 0;
    }
    return {
      lateUpdates: t.lateUpdates.length,
      leaks: unmounted ? live : 0,
      duplicateListeners: c.duplicateListeners,
      stale,
      cleanupFaults: t.cleanupFaults,
      churn: this.churn,
      renderErrors: this.phase === 'Crashed' ? 1 : 0,
      liveTimers: c.timers + c.intervals,
      liveListeners: c.listeners,
      liveObservers: c.observers,
      liveSubscriptions: c.subscriptions,
      inFlight: this.kit?.requests.inFlight() ?? 0,
      effectRuns: t.effectRuns,
      effectCleanups: t.effectCleanups,
    };
  }

  /** For reports: the stacks of the late updates in the current scenario. */
  lateUpdateStacks(): string[] {
    return tracker().lateUpdates.map((u) => u.stack);
  }
}
