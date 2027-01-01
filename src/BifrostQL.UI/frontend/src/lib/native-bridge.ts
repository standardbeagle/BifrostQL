/**
 * Promise-based wrapper around the Photino native bridge.
 *
 * Photino injects two primitives on `window.external`:
 *
 *   - `sendMessage(string)` — webview → host (one way, fire-and-forget).
 *   - `receiveMessage(callback)` — host → webview (one callback, all msgs).
 *
 * This module layers a request/response protocol on top:
 *
 *   wire shape: `{ id: string, kind: string, payload?: unknown }`
 *
 * Each outbound request gets a UUID `id`. The host echoes that id back on
 * `{ kind: "result" }` (success) or `{ kind: "error" }` (failure). Unsolicited
 * events from the host carry a host-generated id (the webview ignores it)
 * and any non-result/non-error `kind`; they're fanned out to subscribers
 * registered via `onBridgeEvent`.
 *
 * Design notes:
 *
 * - **Single init**: `window.external.receiveMessage` only supports one
 *   dispatch callback. We register exactly one, the very first time the
 *   module is used, and demultiplex inside it. Subsequent calls to any
 *   exported function reuse the same dispatcher.
 *
 * - **Lazy init**: we don't touch `window.external` at import time, so the
 *   module is safe to import in SSR/vitest environments where `window` is
 *   absent. `isBridgeAvailable` is the probe; `sendBridgeRequest` and
 *   `onBridgeEvent` throw/short-circuit if the bridge isn't available.
 *
 * - **Timeout**: every request carries its own `setTimeout` so a dead host
 *   doesn't leak pending promises forever. Default is 10s, override via
 *   the `options.timeoutMs` argument. On timeout the module also sends
 *   `{ kind: "cancel", payload: { id } }`: the host cancels that request's
 *   CancellationToken, so a timed-out query stops on the database too.
 *
 * - **Malformed inbound**: the dispatcher swallows JSON parse failures and
 *   shape mismatches with a console warning. A single bad message must not
 *   take down the subscription — otherwise one corrupt host push would
 *   kill the entire webview-to-host channel.
 */

import { randomUuid } from "@bifrostql/react";
export interface BridgeRequestOptions {
  /**
   * Hard deadline in milliseconds after which the request rejects with a
   * `BridgeError("timeout", ...)`. Default 10000.
   */
  timeoutMs?: number;
  /**
   * Aborting rejects the request with `BridgeError("aborted", ...)` and tells
   * the host to cancel it (native: a `cancel` message; HTTP: the fetch is
   * aborted, which cancels the request's token on the host).
   */
  signal?: AbortSignal;
}

function abortedError(kind: string): BridgeError {
  return new BridgeError("aborted", `Bridge request "${kind}" was cancelled`);
}

/**
 * Error thrown when a bridge request fails. The `kind` mirrors the wire
 * `kind` for host-originated failures (`"error"`) and uses synthetic names
 * (`"timeout"`, `"unavailable"`) for client-side faults so call sites can
 * branch on failure mode without string-matching the message.
 */
export class BridgeError extends Error {
  constructor(
    public readonly kind: string,
    message: string,
    /** Where the database said the statement went wrong, when it said. */
    public readonly location?: BridgeErrorLocation,
    /**
     * A plain sentence for the kind of refusal ("This database is open
     * read-only, so it cannot be changed."), when the host knows it. The
     * message stays the database's own text.
     */
    public readonly summary?: string
  ) {
    super(message);
    this.name = "BridgeError";
  }
}

/**
 * Where in the statement the host's database reported an error: `position` is
 * PostgreSQL's 1-based character index into the statement, `line` SQL Server's
 * 1-based line. Each is present only when the engine reported it.
 */
export interface BridgeErrorLocation {
  position?: number;
  line?: number;
}

/**
 * An error as one block of text: the host's plain summary, when it sent one,
 * on the line above the database's own words (R2-08). For a surface that shows
 * an error as text; the SQL console lays the two out itself.
 */
export function bridgeErrorText(error: unknown): string {
  if (error instanceof BridgeError && error.summary) return `${error.summary}\n${error.message}`;
  return error instanceof Error ? error.message : String(error);
}

/** The error a host error payload (`{ message, position?, line?, summary? }`) describes. */
export function bridgeErrorFromPayload(payload: unknown): BridgeError {
  return new BridgeError("error", extractErrorMessage(payload), extractErrorLocation(payload), extractErrorSummary(payload));
}

/** The host's plain `summary` of an error payload, or undefined. */
function extractErrorSummary(payload: unknown): string | undefined {
  if (!payload || typeof payload !== "object") return undefined;
  const { summary } = payload as { summary?: unknown };
  return typeof summary === "string" && summary.trim() !== "" ? summary : undefined;
}

/** The `position` / `line` of an error payload, or undefined when it has neither. */
function extractErrorLocation(payload: unknown): BridgeErrorLocation | undefined {
  if (!payload || typeof payload !== "object") return undefined;
  const { position, line } = payload as { position?: unknown; line?: unknown };
  const location: BridgeErrorLocation = {};
  if (typeof position === "number" && position > 0) location.position = position;
  if (typeof line === "number" && line > 0) location.line = line;
  return location.position === undefined && location.line === undefined ? undefined : location;
}

// Default request timeout. Chosen to be comfortably longer than any
// reasonable host-side handler while still bounded enough that a
// genuinely-hung C# task surfaces as a UI error rather than a
// silently-leaking promise.
const DEFAULT_TIMEOUT_MS = 10_000;

// Reserved request kind, mirrored by BridgeDispatcher.CancelKind on the host.
const CANCEL_KIND = "cancel";

// Shape of the wire envelope. `payload` is typed as unknown because it can
// be anything the caller passes, including primitives (number, string) as
// well as objects — the C# side mirrors it with System.Text.Json.JsonElement.
interface Envelope {
  id: string;
  kind: string;
  payload?: unknown;
}

// A single outstanding request. We keep resolve/reject and the timeout
// handle together so the dispatcher can fire the right one and cancel the
// timer atomically.
interface PendingRequest {
  resolve: (value: unknown) => void;
  reject: (reason: unknown) => void;
  timeoutHandle: ReturnType<typeof setTimeout>;
}

// Module-scoped dispatcher state. Intentionally not exported — the public
// API is the three functions below. Tests reset this state by using
// `vi.resetModules()` + dynamic import to get a fresh module instance.
const pending = new Map<string, PendingRequest>();
const listeners = new Map<string, Set<(payload: unknown) => void>>();
let dispatcherInstalled = false;

/**
 * Route the opt-in HTTP transport answers on. Only reachable when the host was
 * started with `--enable-http-bridge`; see HttpBridgeHost on the C# side for why
 * that is a testing affordance rather than a product surface.
 */
const HTTP_BRIDGE_PREFIX = "/_bridge";

// Null until probed. The probe runs once and its result is cached, because the
// answer cannot change without restarting the host.
let httpBridgeAvailable: boolean | null = null;

/**
 * Probes whether a Photino native bridge is present. Safe to call in any
 * environment: returns `false` in Node, SSR, or unit tests that haven't
 * installed a fake `window.external`.
 */
export function isBridgeAvailable(): boolean {
  if (typeof window === "undefined") {
    return false;
  }
  const ext = (window as Window).external;
  return (
    !!ext &&
    typeof ext.sendMessage === "function" &&
    typeof ext.receiveMessage === "function"
  );
}

/**
 * Sends a request to the host and returns a promise that resolves with the
 * host's `result` payload or rejects with a `BridgeError`.
 *
 * @throws `BridgeError("unavailable", ...)` if no bridge is present.
 */
export function sendBridgeRequest<T = unknown>(
  kind: string,
  payload?: unknown,
  options?: BridgeRequestOptions
): Promise<T> {
  if (!isBridgeAvailable()) {
    // Fall through to the HTTP transport when the host offers it. The native
    // channel always wins when present: it is the real one, and it does not
    // require the host to have opened a socket for the bridge at all.
    if (httpBridgeAvailable) {
      return sendHttpBridgeRequest<T>(kind, payload, options);
    }
    return Promise.reject(
      new BridgeError(
        "unavailable",
        "Photino native bridge is not available in this environment"
      )
    );
  }

  ensureDispatcherInstalled();

  const signal = options?.signal;
  if (signal?.aborted) return Promise.reject(abortedError(kind));

  const id = generateRequestId();
  const envelope: Envelope = { id, kind, payload };
  const timeoutMs = options?.timeoutMs ?? DEFAULT_TIMEOUT_MS;

  return new Promise<T>((resolvePromise, rejectPromise) => {
    // Every settle path detaches the abort listener.
    const onAbort = () => {
      const request = pending.get(id);
      if (!request) return;
      clearTimeout(request.timeoutHandle);
      pending.delete(id);
      sendCancel(id);
      rejectPromise(abortedError(kind));
    };
    const resolve = (value: unknown) => {
      signal?.removeEventListener("abort", onAbort);
      resolvePromise(value as T);
    };
    const reject = (reason: unknown) => {
      signal?.removeEventListener("abort", onAbort);
      rejectPromise(reason);
    };

    // Arm the timeout first so that even a synchronously-throwing
    // sendMessage (should not happen, but defensive) leaves no dangling
    // entry in the pending map.
    const timeoutHandle = setTimeout(() => {
      pending.delete(id);
      sendCancel(id);
      reject(
        new BridgeError(
          "timeout",
          `Bridge request "${kind}" (${id}) timed out after ${timeoutMs}ms`
        )
      );
    }, timeoutMs);

    pending.set(id, {
      resolve,
      reject,
      timeoutHandle,
    });
    signal?.addEventListener("abort", onAbort, { once: true });

    try {
      window.external.sendMessage(JSON.stringify(envelope));
    } catch (err) {
      clearTimeout(timeoutHandle);
      pending.delete(id);
      reject(
        new BridgeError(
          "send-failed",
          err instanceof Error ? err.message : String(err)
        )
      );
    }
  });
}

/**
 * Tells the host to cancel request `id`. Best effort: the request has already
 * been rejected locally, and a host that finished meanwhile ignores it.
 */
function sendCancel(id: string): void {
  try {
    window.external.sendMessage(
      JSON.stringify({ id: generateRequestId(), kind: CANCEL_KIND, payload: { id } } satisfies Envelope)
    );
  } catch (err) {
    console.warn(`[native-bridge] could not send cancel for ${id}`, err);
  }
}

/**
 * Subscribes to unsolicited host events of a given kind. Returns an
 * unsubscribe function. Multiple subscribers may share the same kind; they
 * receive the payload in registration order.
 */
export function onBridgeEvent(
  kind: string,
  handler: (payload: unknown) => void
): () => void {
  if (!isBridgeAvailable()) {
    // Subscribing in an environment without a bridge is a silent no-op
    // rather than an exception — call sites can wire handlers
    // unconditionally and the absence just means "no events will fire".
    return () => {
      /* noop */
    };
  }
  ensureDispatcherInstalled();

  let set = listeners.get(kind);
  if (!set) {
    set = new Set();
    listeners.set(kind, set);
  }
  set.add(handler);

  return () => {
    const current = listeners.get(kind);
    if (!current) return;
    current.delete(handler);
    if (current.size === 0) {
      listeners.delete(kind);
    }
  };
}

/**
 * Registers the single receiveMessage dispatcher with the Photino bridge.
 * Safe to call repeatedly — only the first call wires up the real handler.
 */
function ensureDispatcherInstalled(): void {
  if (dispatcherInstalled) return;
  if (!isBridgeAvailable()) return;
  window.external.receiveMessage(dispatchInbound);
  dispatcherInstalled = true;
}

/**
 * Core inbound dispatch. Parses the JSON envelope, routes `result`/`error`
 * back to the owning pending request, and fans out all other kinds to the
 * event listeners. Any failure mode — malformed JSON, unknown id, handler
 * throw — is isolated so the subscription stays live.
 */
function dispatchInbound(raw: string): void {
  let envelope: Envelope;
  try {
    envelope = JSON.parse(raw) as Envelope;
  } catch {
    // Host sent non-JSON. Nothing we can correlate, so log and drop.
    // Not using console.error because this is recoverable noise.
    console.warn("[native-bridge] dropped malformed inbound message", raw);
    return;
  }

  if (
    !envelope ||
    typeof envelope.id !== "string" ||
    typeof envelope.kind !== "string"
  ) {
    console.warn("[native-bridge] dropped envelope with bad shape", envelope);
    return;
  }

  if (envelope.kind === "result" || envelope.kind === "error") {
    const request = pending.get(envelope.id);
    if (!request) {
      // Response to a request we've already timed out or never made. Drop
      // silently — this is expected when a slow handler finally replies
      // after the timer has fired.
      return;
    }
    clearTimeout(request.timeoutHandle);
    pending.delete(envelope.id);
    if (envelope.kind === "result") {
      request.resolve(envelope.payload);
    } else {
      request.reject(bridgeErrorFromPayload(envelope.payload));
    }
    return;
  }

  const set = listeners.get(envelope.kind);
  if (!set || set.size === 0) {
    // Unsubscribed event kind. Not worth warning about — the host is
    // allowed to push events the current UI screen doesn't care about.
    return;
  }
  for (const handler of set) {
    try {
      handler(envelope.payload);
    } catch (err) {
      // A listener blowing up must not wedge siblings or the dispatcher.
      console.error(
        `[native-bridge] listener for "${envelope.kind}" threw`,
        err
      );
    }
  }
}

/**
 * Pulls a human-readable message out of an `error` envelope payload. The
 * host is expected to send `{ message: string }` but we defensively handle
 * other shapes so a broken host doesn't surface as `undefined` in the UI.
 */
function extractErrorMessage(payload: unknown): string {
  if (
    payload &&
    typeof payload === "object" &&
    "message" in payload &&
    typeof (payload as { message: unknown }).message === "string"
  ) {
    return (payload as { message: string }).message;
  }
  return "Bridge returned an error with no message";
}

/**
 * A short-lived correlation id: `@bifrostql/react`'s `randomUuid`, which
 * works without `crypto.randomUUID` (a plain-HTTP LAN origin is not a secure
 * context) and never repeats within the webview.
 */
function generateRequestId(): string {
  return randomUuid();
}

/**
 * Probes for the opt-in HTTP transport and caches the answer. Returns true when
 * a bridge — native or HTTP — is usable, which is what gates the desktop-only
 * editor panes.
 *
 * Callers must await this before reading `isSqlBridgeAvailable()` in an
 * environment that might be using the HTTP transport; the native probe is
 * synchronous, this one cannot be.
 */
export async function probeBridgeAvailability(): Promise<boolean> {
  if (isBridgeAvailable()) return true;
  if (httpBridgeAvailable !== null) return httpBridgeAvailable;
  if (typeof fetch !== "function") {
    httpBridgeAvailable = false;
    return false;
  }
  try {
    const response = await fetch(HTTP_BRIDGE_PREFIX, { method: "GET" });
    // A 200 is NOT enough. The UI host serves the SPA from a catch-all fallback,
    // so an unknown path answers 200 with index.html — probing on status alone
    // reports the bridge as present on every host, showing panes whose every
    // call then fails. Require the endpoint's own marker in a JSON body.
    const body = response.ok ? await response.json().catch(() => null) : null;
    httpBridgeAvailable = body?.enabled === true;
  } catch {
    // A host without the flag simply has no such route; that is the normal case,
    // not an error worth surfacing.
    httpBridgeAvailable = false;
  }
  return httpBridgeAvailable;
}

/** True when a bridge of either kind is usable. Synchronous; probe first. */
export function isAnyBridgeAvailable(): boolean {
  return isBridgeAvailable() || httpBridgeAvailable === true;
}

/** Test seam: forget the cached probe result. */
export function resetHttpBridgeProbeForTests(): void {
  httpBridgeAvailable = null;
}

async function sendHttpBridgeRequest<T>(
  kind: string,
  payload: unknown,
  options?: BridgeRequestOptions
): Promise<T> {
  const timeoutMs = options?.timeoutMs ?? DEFAULT_TIMEOUT_MS;
  const signal = options?.signal;
  if (signal?.aborted) throw abortedError(kind);
  const controller = new AbortController();
  let timedOut = false;
  const timer = setTimeout(() => {
    timedOut = true;
    controller.abort();
  }, timeoutMs);
  const onAbort = () => controller.abort();
  signal?.addEventListener("abort", onAbort, { once: true });
  try {
    const response = await fetch(`${HTTP_BRIDGE_PREFIX}/${encodeURIComponent(kind)}`, {
      method: "POST",
      headers: {
        "content-type": "application/json",
        // Preflight-forcing marker the server requires (CSRF guard, M24b).
        "x-bifrost-bridge": "1",
      },
      body: JSON.stringify(payload ?? null),
      signal: controller.signal,
    });
    const body = (await response.json().catch(() => null)) as
      | { result?: unknown; message?: string }
      | null;
    if (!response.ok) {
      throw new BridgeError(
        "error",
        body?.message ?? `Bridge request "${kind}" failed`,
        extractErrorLocation(body),
        extractErrorSummary(body),
      );
    }
    return body?.result as T;
  } catch (error) {
    if (error instanceof BridgeError) throw error;
    if (error instanceof Error && error.name === "AbortError") {
      if (!timedOut) throw abortedError(kind);
      throw new BridgeError("timeout", `Bridge request "${kind}" timed out after ${timeoutMs}ms`);
    }
    throw new BridgeError("error", error instanceof Error ? error.message : String(error));
  } finally {
    clearTimeout(timer);
    signal?.removeEventListener("abort", onAbort);
  }
}
