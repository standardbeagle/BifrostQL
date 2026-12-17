/**
 * Controllable deferreds. Every promise the hook starts through the kit (a fetch, a GraphQL call, a
 * route loader, a lazy import) is request N, numbered in the order the hook started them, and stays
 * pending until the scenario resolves, rejects or aborts it. This is the async form of a pause point:
 * the scenario picks the order in which the outside world answers.
 */

/** What the scenario did to a request. The hook's own abort is tracked apart (`abortedByHook`). */
export type RequestStatus = 'pending' | 'resolved' | 'rejected' | 'aborted';

export interface Request {
  /** 1-based, in start order across every deferred source of the session. */
  readonly n: number;
  /** The source's label: `fetch`, or the name given to `kit.deferred(label)`. */
  readonly label: string;
  /** The arguments the hook passed. */
  readonly args: readonly unknown[];
  /** What the scenario has done to it. */
  status: RequestStatus;
  /** True once the hook aborted it through its AbortSignal. */
  abortedByHook: boolean;
  /** Started and aborted by the hook within one step (a StrictMode remount's first effect run). It
   *  has no number: rN skips it. */
  transient: boolean;
  /** The step the hook started it in. */
  readonly step: number;
}

export interface DeferredOptions {
  /** Finds the AbortSignal in the call's arguments, if the call takes one. */
  signal?: (args: readonly unknown[]) => AbortSignal | undefined | null;
  /** The value a `resolve` with no explicit value settles the request with. Default `{ request: n }`. */
  respond?: (req: Request) => unknown;
  /** Turns the value into what the promise resolves to (fetch wraps it in a Response). */
  wrap?: (value: unknown, req: Request) => unknown;
  /** The error a `reject` with no explicit error rejects with. Default `new Error('request N failed')`. */
  fail?: (req: Request) => unknown;
}

interface Entry {
  req: Request;
  resolve: (v: unknown) => void;
  reject: (e: unknown) => void;
  opts: DeferredOptions;
}

function abortError(): unknown {
  try {
    return new DOMException('The operation was aborted.', 'AbortError');
  } catch {
    const e = new Error('The operation was aborted.');
    e.name = 'AbortError';
    return e;
  }
}

export class Requests {
  private readonly entries: Entry[] = [];

  /** @param step the session's step counter, so an abort in the starting step marks the request transient. */
  constructor(private readonly step: () => number = () => 0) {}

  private numbered(): Entry[] {
    return this.entries.filter((e) => !e.req.transient);
  }

  /** A function standing in for any promise-returning dependency: each call is a new request. */
  deferred<A extends unknown[] = unknown[], R = unknown>(label: string, opts: DeferredOptions = {}): (...args: A) => Promise<R> {
    return (...args: A) => this.start(label, args, opts) as Promise<R>;
  }

  /** A `fetch` whose every call is a request. Install it with `kit.installFetch()`. */
  fetch(opts: Omit<DeferredOptions, 'signal' | 'wrap'> & { status?: (req: Request) => number } = {}): typeof fetch {
    return this.deferred('fetch', {
      ...opts,
      signal: (args) => (args[1] as RequestInit | undefined)?.signal ?? (args[0] as globalThis.Request | undefined)?.signal,
      wrap: (value, req) =>
        value instanceof Response
          ? value
          : new Response(JSON.stringify(value), {
              status: opts.status?.(req) ?? 200,
              headers: { 'content-type': 'application/json' },
            }),
    }) as unknown as typeof fetch;
  }

  private start(label: string, args: readonly unknown[], opts: DeferredOptions): Promise<unknown> {
    let resolve!: (v: unknown) => void;
    let reject!: (e: unknown) => void;
    const promise = new Promise((res, rej) => {
      resolve = res;
      reject = rej;
    });
    const req: Request = { n: 0, label, args, status: 'pending', abortedByHook: false, transient: false, step: this.step() };
    const entry: Entry = { req, resolve, reject, opts };
    this.entries.push(entry);
    this.renumber();
    const signal = opts.signal?.(args);
    if (signal) {
      const onAbort = () => {
        if (req.abortedByHook) return;
        req.abortedByHook = true;
        if (req.status === 'pending' && req.step === this.step()) req.transient = true;
        this.renumber();
        if (req.status === 'pending') reject(abortError());
      };
      if (signal.aborted) onAbort();
      else signal.addEventListener('abort', onAbort, { once: true });
    }
    return promise;
  }

  private renumber(): void {
    let n = 0;
    for (const e of this.entries) (e.req as { n: number }).n = e.req.transient ? 0 : ++n;
  }

  /** Request n, or undefined when the hook has not started that many. Transient requests are skipped. */
  get(n: number): Request | undefined {
    return this.numbered()[n - 1]?.req;
  }

  /** Every numbered request, in start order. */
  all(): readonly Request[] {
    return this.numbered().map((e) => e.req);
  }

  /** Every request, transient ones included. */
  started(): readonly Request[] {
    return this.entries.map((e) => e.req);
  }

  /** Requests the scenario has not settled and the hook has not aborted. */
  inFlight(): number {
    return this.numbered().filter((e) => e.req.status === 'pending' && !e.req.abortedByHook).length;
  }

  /** Settles request n. Returns false when there is no such pending request. */
  resolve(n: number, value?: unknown): boolean {
    const e = this.numbered()[n - 1];
    if (!e || e.req.status !== 'pending') return false;
    e.req.status = 'resolved';
    if (e.req.abortedByHook) return true; // the hook's promise already rejected with AbortError
    const v = value !== undefined ? value : e.opts.respond ? e.opts.respond(e.req) : { request: n };
    e.resolve(e.opts.wrap ? e.opts.wrap(v, e.req) : v);
    return true;
  }

  reject(n: number, error?: unknown): boolean {
    const e = this.numbered()[n - 1];
    if (!e || e.req.status !== 'pending') return false;
    e.req.status = 'rejected';
    if (e.req.abortedByHook) return true;
    e.reject(error !== undefined ? error : e.opts.fail ? e.opts.fail(e.req) : new Error(`request ${n} failed`));
    return true;
  }

  /** The outside world aborts request n (a dropped connection): it rejects with an AbortError. */
  abort(n: number): boolean {
    const e = this.numbered()[n - 1];
    if (!e || e.req.status !== 'pending') return false;
    e.req.status = 'aborted';
    if (!e.req.abortedByHook) e.reject(abortError());
    return true;
  }
}

/** A pub/sub channel whose live subscribers the kit counts. */
export interface Emitter<T = unknown> {
  subscribe(fn: (value: T) => void): () => void;
  emit(value: T): void;
  readonly subscribers: number;
}

/** An external store for useSyncExternalStore, with counted subscribers. */
export interface Store<T> {
  subscribe(fn: () => void): () => void;
  getSnapshot(): T;
  set(value: T): void;
  readonly subscribers: number;
}

export function createEmitter<T>(count: (delta: 1 | -1) => void): Emitter<T> {
  const subs = new Set<{ fn: (v: T) => void }>();
  return {
    subscribe(fn) {
      const box = { fn };
      subs.add(box);
      count(1);
      let done = false;
      return () => {
        if (done) return;
        done = true;
        subs.delete(box);
        count(-1);
      };
    },
    emit(value) {
      for (const s of [...subs]) s.fn(value);
    },
    get subscribers() {
      return subs.size;
    },
  };
}

export function createStore<T>(initial: T, count: (delta: 1 | -1) => void): Store<T> {
  let value = initial;
  const emitter = createEmitter<void>(count);
  return {
    subscribe: (fn) => emitter.subscribe(() => fn()),
    getSnapshot: () => value,
    set(v) {
      value = v;
      emitter.emit();
    },
    get subscribers() {
      return emitter.subscribers;
    },
  };
}
