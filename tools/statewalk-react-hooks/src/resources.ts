/**
 * Live-resource accounting: timers, intervals, animation frames, DOM listeners, observers and kit
 * subscriptions. Each one is attributed to the code that created it, read from the call stack: a
 * resource created from a node_modules frame (React's scheduler, TanStack Query's GC timer) is not the
 * hook's, so it never counts as the hook's leak.
 */
import { fileURLToPath } from 'node:url';
import { dirname } from 'node:path';

const KIT_DIR = (() => {
  try {
    return dirname(fileURLToPath(import.meta.url));
  } catch {
    return '';
  }
})();

// Captured at load, before any scenario fakes timers: Vitest's fake timers fake setImmediate too.
const realImmediate: (fn: () => void) => unknown =
  (globalThis as any).setImmediate?.bind(globalThis) ?? ((fn: () => void) => Promise.resolve().then(fn));

/** Decides whether a stack frame's file is the code under test. Default: not node_modules, not this kit. */
export type OwnCode = (file: string) => boolean;

export const defaultOwnCode: OwnCode = (file) => !file.includes('/node_modules/');

function callerFile(): string {
  const stack = new Error().stack ?? '';
  for (const line of stack.split('\n').slice(1)) {
    const m = line.match(/\(?((?:file:\/\/)?\/[^():]+|node:[^():]+)(?::\d+){0,2}\)?\s*$/);
    if (!m) continue;
    let file = m[1];
    if (file.startsWith('file://')) file = fileURLToPath(file);
    if (file.startsWith('node:')) continue;
    if (KIT_DIR && file.startsWith(KIT_DIR)) continue;
    return file;
  }
  return '';
}

interface Listener {
  type: string;
  listener: unknown;
  capture: boolean;
  owned: boolean;
}

export interface ResourceCounts {
  /** Pending setTimeout callbacks and requestAnimationFrame callbacks the code under test created. */
  timers: number;
  /** Uncleared setInterval timers the code under test created. */
  intervals: number;
  /** DOM event listeners the code under test added and has not removed. */
  listeners: number;
  /** (target, event type) pairs holding more than one of those listeners. */
  duplicateListeners: number;
  /** ResizeObserver, IntersectionObserver and MutationObserver instances still observing something. */
  observers: number;
  /** Subscribers on kit emitters and stores. */
  subscriptions: number;
}

/** Installs the patches. `restore()` takes every one back out. */
export class ResourceTracker {
  private readonly timers = new Map<unknown, 'timeout' | 'interval' | 'frame'>();
  private readonly listeners = new Map<EventTarget, Listener[]>();
  private readonly observers = new Set<{ live: boolean }>();
  private subscriptionCount = 0;
  /** Zero-delay timers run as macrotasks so far: the session's drain stops once these stop firing. */
  zeroDelayRuns = 0;
  private readonly undo: Array<() => void> = [];

  /**
   * @param own decides which source files are the code under test.
   * @param zeroDelayAsMacrotask when it answers true (fake timers are on), a setTimeout with no delay runs
   *   as the next macrotask instead of on the fake clock. @sinonjs/fake-timers schedules a zero-delay timer
   *   created inside another timer's callback one millisecond ahead, so advancing by 0 never reaches it,
   *   and TanStack Query notifies observers through exactly such timers. A browser runs it next.
   */
  constructor(
    private readonly own: OwnCode = defaultOwnCode,
    private readonly zeroDelayAsMacrotask: () => boolean = () => false,
  ) {}

  private owned(): boolean {
    const file = callerFile();
    return file !== '' && this.own(file);
  }

  install(): void {
    this.patchTimers();
    this.patchListeners();
    this.patchObservers();
  }

  restore(): void {
    while (this.undo.length) this.undo.pop()!();
    this.timers.clear();
    this.listeners.clear();
    this.observers.clear();
    this.subscriptionCount = 0;
  }

  /** Kit emitters and stores report their subscribers here. */
  subscribed(delta: 1 | -1): void {
    this.subscriptionCount += delta;
  }

  counts(): ResourceCounts {
    let timers = 0;
    let intervals = 0;
    for (const kind of this.timers.values()) {
      if (kind === 'interval') intervals++;
      else timers++;
    }
    let listeners = 0;
    let duplicateListeners = 0;
    for (const list of this.listeners.values()) {
      const byType = new Map<string, number>();
      for (const l of list) {
        if (!l.owned) continue;
        listeners++;
        byType.set(l.type, (byType.get(l.type) ?? 0) + 1);
      }
      for (const n of byType.values()) if (n > 1) duplicateListeners++;
    }
    let observers = 0;
    for (const o of this.observers) if (o.live) observers++;
    return { timers, intervals, listeners, duplicateListeners, observers, subscriptions: this.subscriptionCount };
  }

  private replace<T extends object, K extends keyof T>(obj: T, key: K, value: T[K]): void {
    const had = Object.prototype.hasOwnProperty.call(obj, key);
    const old = obj[key];
    obj[key] = value;
    this.undo.push(() => {
      if (had) obj[key] = old;
      else delete obj[key];
    });
  }

  private patchTimers(): void {
    const g = globalThis as any;
    const timers = this.timers;
    const self = this;
    const setT = g.setTimeout;
    const clearT = g.clearTimeout;
    const setI = g.setInterval;
    const clearI = g.clearInterval;
    const immediate = realImmediate;
    this.replace(g, 'setTimeout', function (fn: unknown, ms?: number, ...rest: unknown[]) {
      if (typeof fn !== 'function') return setT(fn, ms, ...rest);
      const owned = self.owned();
      if (!ms && self.zeroDelayAsMacrotask()) {
        const handle = { zeroDelay: true, cancelled: false };
        if (owned) timers.set(handle, 'timeout');
        immediate(() => {
          timers.delete(handle);
          if (handle.cancelled) return;
          self.zeroDelayRuns++;
          (fn as Function)(...rest);
        });
        return handle;
      }
      const id = setT(function (this: unknown, ...args: unknown[]) {
        timers.delete(id);
        return (fn as Function).apply(this, args);
      }, ms, ...rest);
      if (owned) timers.set(id, 'timeout');
      return id;
    });
    this.replace(g, 'clearTimeout', function (id: unknown) {
      timers.delete(id);
      if (id && typeof id === 'object' && (id as { zeroDelay?: boolean }).zeroDelay) {
        (id as { cancelled: boolean }).cancelled = true;
        return;
      }
      return clearT(id);
    });
    this.replace(g, 'setInterval', function (fn: unknown, ms?: number, ...rest: unknown[]) {
      const owned = self.owned();
      const id = setI(fn, ms, ...rest);
      if (owned) timers.set(id, 'interval');
      return id;
    });
    this.replace(g, 'clearInterval', function (id: unknown) {
      timers.delete(id);
      return clearI(id);
    });
    if (typeof g.requestAnimationFrame === 'function') {
      const raf = g.requestAnimationFrame;
      const caf = g.cancelAnimationFrame;
      this.replace(g, 'requestAnimationFrame', function (fn: FrameRequestCallback) {
        const owned = self.owned();
        const id = raf((t: number) => {
          timers.delete(`raf:${id}`);
          fn(t);
        });
        if (owned) timers.set(`raf:${id}`, 'frame');
        return id;
      });
      this.replace(g, 'cancelAnimationFrame', function (id: number) {
        timers.delete(`raf:${id}`);
        return caf(id);
      });
    }
  }

  /** Every distinct prototype that owns addEventListener: under jsdom, `window` and the DOM inherit from
   *  jsdom's EventTarget, which is not Node's global one. */
  private static listenerOwners(): EventTarget[] {
    const g = globalThis as any;
    const seeds = [g.EventTarget?.prototype, g.window?.EventTarget?.prototype, g.window, g.document, g.document?.body];
    const owners = new Set<EventTarget>();
    for (const seed of seeds) {
      let o = seed;
      while (o && !Object.prototype.hasOwnProperty.call(o, 'addEventListener')) o = Object.getPrototypeOf(o);
      if (o) owners.add(o);
    }
    return [...owners];
  }

  private patchListeners(): void {
    for (const proto of ResourceTracker.listenerOwners()) this.patchListenerProto(proto);
  }

  private patchListenerProto(proto: EventTarget): void {
    const add = proto.addEventListener;
    const remove = proto.removeEventListener;
    const map = this.listeners;
    const self = this;
    const capture = (o: unknown) => (typeof o === 'boolean' ? o : !!(o as AddEventListenerOptions | undefined)?.capture);
    const drop = (target: EventTarget, type: string, listener: unknown, cap: boolean) => {
      const list = map.get(target);
      if (!list) return;
      const i = list.findIndex((l) => l.type === type && l.listener === listener && l.capture === cap);
      if (i >= 0) list.splice(i, 1);
    };
    this.replace(proto, 'addEventListener', function (this: EventTarget, type: string, listener: any, options?: any) {
      add.call(this, type, listener, options);
      if (!listener) return;
      const cap = capture(options);
      const list = map.get(this) ?? [];
      if (list.some((l) => l.type === type && l.listener === listener && l.capture === cap)) return;
      list.push({ type, listener, capture: cap, owned: self.owned() });
      map.set(this, list);
      const target = this;
      if (typeof options === 'object' && options?.once) {
        add.call(this, type, () => drop(target, type, listener, cap), { once: true, capture: cap });
      }
      if (typeof options === 'object' && options?.signal) {
        const signal = options.signal as AbortSignal;
        if (signal.aborted) drop(target, type, listener, cap);
        else add.call(signal, 'abort', () => drop(target, type, listener, cap), { once: true });
      }
    } as typeof proto.addEventListener);
    this.replace(proto, 'removeEventListener', function (this: EventTarget, type: string, listener: any, options?: any) {
      remove.call(this, type, listener, options);
      drop(this, type, listener, capture(options));
    } as typeof proto.removeEventListener);
  }

  private patchObservers(): void {
    const g = globalThis as any;
    const self = this;
    for (const name of ['MutationObserver', 'ResizeObserver', 'IntersectionObserver']) {
      const Base = g[name];
      if (typeof Base !== 'function') continue;
      const Tracked = class extends Base {
        __sw = { live: false, targets: 0, owned: self.owned() };
        observe(...args: unknown[]) {
          this.__sw.targets++;
          this.__sw.live = this.__sw.owned;
          if (this.__sw.owned) self.observers.add(this.__sw);
          return super.observe(...args);
        }
        unobserve(...args: unknown[]) {
          this.__sw.targets = Math.max(0, this.__sw.targets - 1);
          if (this.__sw.targets === 0) this.__sw.live = false;
          return super.unobserve?.(...args);
        }
        disconnect() {
          this.__sw.targets = 0;
          this.__sw.live = false;
          return super.disconnect();
        }
      };
      this.replace(g, name, Tracked);
    }
  }
}
