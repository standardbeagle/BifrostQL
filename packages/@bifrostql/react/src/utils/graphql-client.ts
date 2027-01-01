import type { BifrostConfig } from '../types';
import { AUTH_GATE, AuthGate } from './auth-gate';
import {
  validationCode,
  validationMessage,
  type FieldValidationError,
} from './validation';

/** One entry of a GraphQL response's `errors` list, as the server sent it. */
export interface GraphQLErrorEntry {
  message: string;
  locations?: ReadonlyArray<{ line: number; column: number }>;
  path?: ReadonlyArray<string | number>;
  extensions?: { code?: string; [key: string]: unknown };
}

interface GraphQLResponse<T> {
  data?: T;
  errors?: GraphQLErrorEntry[];
}

/**
 * Typed failure surfaced when a request fails authentication (HTTP `401` or a
 * GraphQL auth error) and the failure could not be recovered — either no
 * `refreshToken` hook was configured, the refresh attempt threw, or the single
 * retry still failed authentication.
 *
 * Consumers can use `instanceof BifrostAuthError` to distinguish an
 * unrecoverable session failure from ordinary request/GraphQL errors.
 */
export class BifrostAuthError extends Error {
  /** The underlying error that triggered the auth failure, when available. */
  readonly cause?: unknown;

  constructor(message: string, cause?: unknown) {
    super(message);
    this.name = 'BifrostAuthError';
    this.cause = cause;
  }
}

/**
 * Typed failure surfaced when the server answers with a GraphQL `errors` list
 * that is not an authentication failure. The message is every error's message,
 * joined with `; `.
 *
 * Use `code` to tell conditions apart (`CONFLICT`, `ACCESS_DENIED`, an
 * application's own code) instead of matching message text.
 */
export class BifrostGraphQLError extends Error {
  /** `extensions.code` of the first error that has one. */
  readonly code?: string;
  /** Every error the server sent, unchanged. */
  readonly errors: readonly GraphQLErrorEntry[];
  /**
   * The refusals the server tied to fields, in the shape
   * {@link BifrostValidationError} uses, so one form path shows a client-side
   * and a server-side refusal under the field. The server ties a constraint
   * refusal to fields when its table's `constraint-messages` lists columns for
   * the constraint (`extensions.columns`): each listed field gets the error's
   * message and code. A batch's `BatchError.failed.index` says which
   * operation it was. Empty when no error names a field.
   */
  readonly fieldErrors: readonly FieldValidationError[];
  /**
   * The answer's `data` when the server sent some alongside the errors (a
   * partial success: the fields that did resolve), else `undefined`.
   */
  readonly data?: unknown;

  constructor(errors: readonly GraphQLErrorEntry[], data?: unknown) {
    super(errors.map((error) => error.message).join('; '));
    this.name = 'BifrostGraphQLError';
    this.data = data;
    this.code = errors.find((error) => error.extensions?.code)?.extensions
      ?.code;
    this.errors = errors;
    this.fieldErrors = serverFieldErrors(errors);
  }
}

/** Each `extensions.columns` field of each error, as a {@link FieldValidationError}. */
function serverFieldErrors(
  errors: readonly GraphQLErrorEntry[],
): FieldValidationError[] {
  const fieldErrors: FieldValidationError[] = [];
  for (const error of errors) {
    const columns = error.extensions?.columns;
    if (!Array.isArray(columns)) continue;
    const code = error.extensions?.code ?? 'BIFROST_EXECUTION_ERROR';
    for (const field of columns) {
      if (typeof field !== 'string') continue;
      fieldErrors.push({ field, message: error.message, code });
    }
  }
  return fieldErrors;
}

/**
 * A write refused on the client, before it was sent, because a value breaks a
 * rule `_dbSchema` publishes for its column. It is shaped like the server's own
 * refusal of the same write, so one error path handles both: a
 * {@link BifrostGraphQLError} whose single error carries the server's message
 * (every refusal's sentence joined with `; `) and its `extensions.code`
 * (`INVALID_VALUE` when every refusal is type-derived, else
 * `BIFROST_EXECUTION_ERROR`). `fieldErrors` adds what the wire does not carry:
 * each refusal with the field it is about.
 *
 * Nothing was sent, so nothing was applied.
 */
export class BifrostValidationError extends BifrostGraphQLError {
  /** Every refusal, with its field, in the server's order. */
  readonly fieldErrors: readonly FieldValidationError[];

  constructor(fieldErrors: readonly FieldValidationError[]) {
    super([
      {
        message: validationMessage(fieldErrors),
        extensions: { code: validationCode(fieldErrors) },
      },
    ]);
    this.name = 'BifrostValidationError';
    this.fieldErrors = fieldErrors;
  }
}

/**
 * Whether a request that threw got a GraphQL answer from the server (its `errors` list), as
 * opposed to ending with none: the fetch failed, the status was not 2xx, or the body was not a
 * GraphQL response. Only a request with no answer may have applied unseen.
 */
export function isGraphQLAnswer(error: unknown): boolean {
  // A client-side refusal was never sent: it is not an answer.
  if (error instanceof BifrostValidationError) return false;
  return (
    error instanceof BifrostGraphQLError ||
    (error instanceof BifrostAuthError &&
      error.cause instanceof BifrostGraphQLError)
  );
}

/**
 * Optional auth-recovery hooks passed to {@link executeGraphQL}. These mirror
 * the `refreshToken` / `onSessionExpired` fields on `BifrostConfig` and are
 * forwarded by the hook layer.
 */
export interface BifrostAuthHandlers {
  /**
   * Invoked on an auth failure to obtain a fresh credential. May return a new
   * bearer token string, or `null`/`undefined` to indicate the token store was
   * refreshed out-of-band (the retry then re-reads via `getToken`).
   */
  refreshToken?: () => string | null | void | Promise<string | null | void>;
  /** Invoked with the typed error when an auth failure could not be recovered. */
  onSessionExpired?: (error: Error) => void;
}

/**
 * `extensions.code` values that mean the caller is not authenticated (HTTP 401
 * semantics), which trigger the token refresh + session-expiry flow. The engine
 * emits neither: its auth failures are an HTTP 401 on the mount. They are the
 * convention for gateways and server operations.
 *
 * Authorization codes (`FORBIDDEN`, `ACCESS_DENIED`) are deliberately excluded:
 * the credential is valid but lacks permission, so refreshing the token and
 * expiring the session is wrong — it would loop or log the user out over a mere
 * permission denial.
 */
const AUTH_ERROR_CODES: ReadonlySet<string> = new Set([
  'UNAUTHENTICATED',
  'UNAUTHORIZED',
]);

/**
 * Only the code decides. A GraphQL answer is never read by its message, so a
 * refusal worded "You are unauthorized to …" (with an application code, the
 * engine's default code, or none, as a binary frame may carry) stays the
 * refusal it is and does not expire the session. A transport that has no
 * codes signals an expired session with status 401.
 */
function isAuthError(error: GraphQLErrorEntry): boolean {
  const code = error.extensions?.code;
  return code !== undefined && AUTH_ERROR_CODES.has(code);
}

/**
 * Compute an exponential backoff delay for retry attempts, capped at 30 seconds.
 *
 * @param attempt - Zero-based retry attempt number.
 * @param baseDelay - Base delay in milliseconds (doubled each attempt).
 * @returns Delay in milliseconds.
 */
export function defaultRetryDelay(attempt: number, baseDelay: number): number {
  return Math.min(baseDelay * 2 ** attempt, 30_000);
}

/**
 * Resolve the bearer token to use for a request, preferring an explicit token
 * (e.g. one just returned by `refreshToken`) over the `getToken` provider.
 */
async function resolveToken(
  getToken?: () => string | null | Promise<string | null>,
  explicitToken?: string | null,
): Promise<string | null> {
  if (explicitToken != null && explicitToken !== '') {
    return explicitToken;
  }
  if (getToken) {
    return await getToken();
  }
  return null;
}

/** Build the request headers, injecting the bearer token when present. */
function buildHeaders(
  headers: Record<string, string>,
  token: string | null,
): Record<string, string> {
  const merged: Record<string, string> = {
    'Content-Type': 'application/json',
    ...headers,
  };
  if (token) {
    merged['Authorization'] = `Bearer ${token}`;
  }
  return merged;
}

/** One GraphQL request handed to a {@link BifrostTransport}. */
export interface BifrostTransportRequest {
  /** The GraphQL document. */
  query: string;
  /** The document's variables; an empty object when it has none. */
  variables: Record<string, unknown>;
  /**
   * The request's headers: the config's `headers`, the bearer token from
   * `getToken` as `Authorization`, and a write's `Idempotency-Key`. A
   * transport that is not HTTP carries the ones its wire has room for.
   */
  headers: Record<string, string>;
  /** Aborts the request; the transport rejects when it fires. */
  signal?: AbortSignal;
}

/**
 * What a {@link BifrostTransport} got back. react reads it the same way for
 * every transport:
 *
 * - `status` 401 is an auth failure (`BifrostAuthError`, the refresh flow);
 * - any other `status` outside 200-299 is a failure with no GraphQL answer
 *   (a plain `Error`; a write repeats its idempotency key on the next call);
 * - otherwise an `errors` list is the server's GraphQL answer
 *   (`BifrostGraphQLError`), carried unchanged, `extensions` and all;
 * - otherwise `data` is the result.
 *
 * Leave `status` out when the wire has none (a socket frame). A transport
 * that cannot reach the server rejects instead of resolving.
 */
export interface BifrostTransportResponse {
  data?: unknown;
  errors?: GraphQLErrorEntry[];
  /** The HTTP status, when the wire has one. */
  status?: number;
  /** The HTTP status text, used in the error message. */
  statusText?: string;
}

/**
 * Sends one GraphQL request over some wire and resolves with the answer. Set
 * it as `BifrostConfig.transport` to route every request react makes (hooks,
 * table reads, exports, schema reads, `useBifrostClient`) somewhere other
 * than an HTTP POST to `endpoint`, for example a binary WebSocket. react keeps
 * the token, refresh, error classification and idempotency rules either way.
 */
export type BifrostTransport = (
  request: BifrostTransportRequest,
) => Promise<BifrostTransportResponse>;

/**
 * The default transport: an HTTP POST of `{ query, variables }` as JSON to
 * `endpoint`. `variables` is left out when empty. A non-2xx response is
 * returned by status alone; its body is not read.
 */
function httpTransport(endpoint: string): BifrostTransport {
  return async ({ query, variables, headers, signal }) => {
    const body: Record<string, unknown> = { query };
    if (Object.keys(variables).length > 0) body.variables = variables;
    const response = await fetch(endpoint, {
      method: 'POST',
      headers,
      body: JSON.stringify(body),
      signal,
    });
    if (!response.ok) {
      return { status: response.status, statusText: response.statusText };
    }
    const json: GraphQLResponse<unknown> = await response.json();
    return {
      status: response.status,
      data: json.data,
      errors: json.errors,
    };
  };
}

/**
 * Read one transport answer.
 *
 * @returns The `data` field on success.
 * @throws {BifrostAuthError} On status `401` or a GraphQL auth error.
 * @throws {BifrostGraphQLError} On any other GraphQL errors.
 * @throws {Error} On other failed statuses or missing data.
 */
function readAnswer<T>(answer: BifrostTransportResponse): T {
  const { status, statusText } = answer;
  const failed = `BifrostQL request failed: HTTP ${status}${
    statusText ? ` ${statusText}` : ''
  }`;
  if (status === 401) {
    throw new BifrostAuthError(failed);
  }

  if (status !== undefined && (status < 200 || status > 299)) {
    throw new Error(failed);
  }

  if (answer.errors && answer.errors.length > 0) {
    const error = new BifrostGraphQLError(
      answer.errors,
      answer.data ?? undefined,
    );
    if (answer.errors.some(isAuthError)) {
      // The cause marks the failure as a GraphQL answer, not a transport failure.
      throw new BifrostAuthError(error.message, error);
    }
    throw error;
  }

  if (answer.data === undefined) {
    throw new Error('BifrostQL answer had no data and no errors');
  }

  return answer.data as T;
}

/**
 * The config fields a request reads: {@link BifrostConfig} or the subset a
 * caller outside a provider (SSR prefetch) has.
 */
export type BifrostRequestConfig = Pick<
  BifrostConfig,
  | 'endpoint'
  | 'headers'
  | 'getToken'
  | 'refreshToken'
  | 'onSessionExpired'
  | 'transport'
>;

/**
 * Run one request with a config's transport (HTTP to `endpoint` when none is
 * set), headers, token and auth hooks. Every request react makes goes
 * through here; `extraHeaders` adds per-request headers such as a write's
 * `Idempotency-Key`.
 */
export function executeWithConfig<T>(
  config: BifrostRequestConfig,
  query: string,
  variables?: Record<string, unknown>,
  options: { signal?: AbortSignal; extraHeaders?: Record<string, string> } = {},
): Promise<T> {
  return runRequest<T>(
    config.transport ?? httpTransport(config.endpoint),
    { ...config.headers, ...options.extraHeaders },
    query,
    variables,
    options.signal,
    config.getToken,
    {
      refreshToken: config.refreshToken,
      onSessionExpired: config.onSessionExpired,
    },
    // Set by `BifrostProvider`; without one a request recovers on its own.
    (config as { [AUTH_GATE]?: AuthGate })[AUTH_GATE],
  );
}

/**
 * Execute a GraphQL request against a BifrostQL endpoint via `fetch`.
 *
 * Handles bearer token injection, JSON serialization, and GraphQL error
 * extraction. On an authentication failure (HTTP `401` or a GraphQL auth
 * error), an optional `refreshToken` hook is invoked, after which the request
 * is retried exactly once with a refreshed credential. If no `refreshToken`
 * hook is configured, the refresh throws, or the single retry still fails
 * authentication, a {@link BifrostAuthError} is thrown and the optional
 * `onSessionExpired` hook is invoked with it.
 *
 * The transport path uses only `fetch`, `AbortSignal`, and `JSON` — all
 * available in React Native — so it is RN-compatible. See the React Native
 * feasibility guide in the docs for known gaps.
 *
 * @typeParam T - The expected shape of the `data` field in the GraphQL response.
 * @param endpoint - The GraphQL endpoint URL.
 * @param headers - Static HTTP headers to include.
 * @param query - The GraphQL query or mutation string.
 * @param variables - Optional GraphQL variables.
 * @param signal - Optional `AbortSignal` for request cancellation.
 * @param getToken - Optional async/sync function returning a bearer token.
 * @param auth - Optional auth-recovery hooks (`refreshToken` / `onSessionExpired`).
 * @returns The `data` field from the GraphQL response.
 * @throws {BifrostAuthError} On an unrecoverable authentication failure.
 * @throws {BifrostGraphQLError} On non-auth GraphQL errors, carrying `code` and `errors`.
 * @throws {Error} On HTTP failure or missing response data.
 *
 * @example
 * ```ts
 * const data = await executeGraphQL<{ users: User[] }>(
 *   'https://api.example.com/graphql',
 *   {},
 *   '{ users { id name } }',
 * );
 * ```
 */
export async function executeGraphQL<T>(
  endpoint: string,
  headers: Record<string, string>,
  query: string,
  variables?: Record<string, unknown>,
  signal?: AbortSignal,
  getToken?: () => string | null | Promise<string | null>,
  auth?: BifrostAuthHandlers,
): Promise<T> {
  return runRequest<T>(
    httpTransport(endpoint),
    headers,
    query,
    variables,
    signal,
    getToken,
    auth,
  );
}

/** Send one request over `transport`, with the token and the one auth retry. */
async function runRequest<T>(
  transport: BifrostTransport,
  headers: Record<string, string>,
  query: string,
  variables: Record<string, unknown> | undefined,
  signal: AbortSignal | undefined,
  getToken: (() => string | null | Promise<string | null>) | undefined,
  auth: BifrostAuthHandlers | undefined,
  gate: AuthGate = new AuthGate(),
): Promise<T> {
  const vars = variables ?? {};
  const send = async (token: string | null) =>
    readAnswer<T>(
      await transport({
        query,
        variables: vars,
        headers: buildHeaders(headers, token),
        signal,
      }),
    );

  const token = await resolveToken(getToken);
  const sentAt = gate.sent();

  try {
    return await send(token);
  } catch (error) {
    if (!(error instanceof BifrostAuthError)) {
      throw error;
    }

    const { refreshToken, onSessionExpired } = auth ?? {};
    if (!refreshToken) {
      gate.expire(sentAt, error, onSessionExpired);
      throw error;
    }

    let refreshedToken: string | null;
    try {
      refreshedToken = await gate.refresh(
        sentAt,
        buildHeaders(headers, token).Authorization,
        async () => {
          const refreshResult = await refreshToken();
          return resolveToken(
            getToken,
            typeof refreshResult === 'string' ? refreshResult : null,
          );
        },
      );
    } catch (refreshError) {
      const failure = new BifrostAuthError(
        'BifrostQL session refresh failed',
        refreshError,
      );
      gate.expire(sentAt, failure, onSessionExpired);
      throw failure;
    }

    try {
      return await send(refreshedToken);
    } catch (retryError) {
      if (retryError instanceof BifrostAuthError) {
        gate.expire(sentAt, retryError, onSessionExpired);
      }
      throw retryError;
    }
  }
}
