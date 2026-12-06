/**
 * Per-request options for the binary transport, and the mapping from the
 * HTTP request features the server honours onto the binary envelope.
 *
 * The HTTP GraphQL mount reads, per request: the body's `query`, `variables`
 * and `operationName`, and the `Idempotency-Key` header. The binary envelope
 * carries each in a field of its own (3, 4, 16, 15). Identity (cookies,
 * `Authorization`) and the profile (`X-BifrostQL-Profile`, `?profile=`) are
 * read once, from the WebSocket upgrade request, and apply to every request
 * on the socket: there is no per-request slot for them, so a per-request
 * header naming one is refused rather than silently dropped.
 */

/** Protobuf field number of `operation_id` on BifrostMessage. */
export const OPERATION_ID_FIELD = 15;

/** Protobuf field number of `operation_name` on BifrostMessage. */
export const OPERATION_NAME_FIELD = 16;

/** The HTTP header the binary envelope's operation id stands in for. */
export const IDEMPOTENCY_KEY_HEADER = "Idempotency-Key";

/**
 * Headers that describe an HTTP body's encoding. A binary frame has its own
 * encoding, so they have no meaning here and are ignored rather than refused:
 * every HTTP-shaped request builder sets them (`@bifrostql/react` adds
 * `Content-Type` to every request it hands a transport).
 */
const BODY_ENCODING_HEADERS = new Set(["content-type", "accept"]);

/** Options for one `query()` / `mutate()` / `stream()` call. */
export interface RequestOptions {
  /** Aborts the request when fired. */
  signal?: AbortSignal;
  /**
   * The caller's operation id for the request's writes (wire field 15): what
   * the HTTP wire carries in the `Idempotency-Key` header. A server that
   * records operation ids answers a retry with the same id with the recorded
   * result instead of running the write again, and refuses with the same
   * `OPERATION_ID_*` codes HTTP uses. Repeat it when retrying a write whose
   * answer never arrived (a dropped socket); mint a new one for a new write.
   */
  operationId?: string;
  /**
   * Which operation of a multi-operation document to run (wire field 16):
   * the HTTP body's `operationName`.
   */
  operationName?: string;
  /**
   * HTTP-style request headers, for callers that build one request shape for
   * either transport. `Idempotency-Key` (any case) becomes `operationId`;
   * `Content-Type` and `Accept`, which describe an HTTP body, are ignored.
   * Any other header throws: the binary wire has no per-request slot for it
   * (identity and profile are read from the WebSocket upgrade request), and
   * dropping it would leave the caller believing the server saw it.
   */
  headers?: Record<string, string>;
}

/** What a request's options resolve to on the wire. */
export interface ResolvedRequestOptions {
  signal?: AbortSignal;
  operationId?: string;
  operationName?: string;
}

function isAbortSignal(value: unknown): value is AbortSignal {
  return (
    typeof value === "object" &&
    value !== null &&
    "aborted" in value &&
    typeof (value as { addEventListener?: unknown }).addEventListener === "function"
  );
}

/**
 * Normalises the third argument of `query()` / `mutate()`, which is either an
 * `AbortSignal` (the original signature) or `RequestOptions`, and maps the
 * `Idempotency-Key` header onto the operation id. Throws for a header the
 * binary wire cannot carry, and for an `Idempotency-Key` header that disagrees
 * with `operationId`.
 */
export function resolveRequestOptions(
  options: AbortSignal | RequestOptions | undefined
): ResolvedRequestOptions {
  if (options === undefined) return {};
  if (isAbortSignal(options)) return { signal: options };

  let operationId = options.operationId;
  for (const [name, value] of Object.entries(options.headers ?? {})) {
    if (BODY_ENCODING_HEADERS.has(name.toLowerCase())) continue;
    if (name.toLowerCase() !== IDEMPOTENCY_KEY_HEADER.toLowerCase()) {
      throw new TypeError(
        `The binary transport cannot carry the "${name}" request header: only ${IDEMPOTENCY_KEY_HEADER} has a ` +
          `per-request field. Identity and profile are read from the WebSocket upgrade request.`
      );
    }
    if (operationId !== undefined && operationId !== value) {
      throw new TypeError(
        `The ${IDEMPOTENCY_KEY_HEADER} header and operationId carry different values.`
      );
    }
    operationId = value;
  }
  return {
    signal: options.signal,
    operationId,
    operationName: options.operationName,
  };
}
