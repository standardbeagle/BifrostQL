import { BinaryWriter, WireType } from "@bufbuild/protobuf/wire";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  BifrostBinaryClient,
  BifrostMessageType,
  BinaryErrorCode,
  MAX_CONCURRENT_REQUESTS_PER_CONNECTION,
  decodeMessage,
  emptyChunkInfo,
  encodeMessage,
  type BifrostMessage,
} from "./index.js";
import { crc32 } from "./chunking.js";
import {
  FakeWebSocket,
  FakeWebSocketReadyState,
  createFakeWebSocketConstructor,
  type FakeWebSocketTracker,
} from "./fake-websocket.js";

const TEST_URL = "ws://test.invalid/bifrost-ws";

function emptyMessage(overrides: Partial<BifrostMessage> = {}): BifrostMessage {
  return {
    requestId: 0,
    type: BifrostMessageType.Query,
    query: "",
    variablesJson: "",
    payload: new Uint8Array(0),
    errors: [],
    chunkInfo: emptyChunkInfo(),
    lastSequence: 0,
    errorCode: "",
    errorCodes: [],
    ...overrides,
  };
}

/**
 * Encodes a Result-frame payload the way the real server does: the standard
 * GraphQL response envelope. The client unwraps exactly one envelope level, so
 * a fake emitting bare data would test a wire shape the server never sends
 * (that mismatch is precisely the bug the envelope unwrap fixed).
 */
function jsonPayload(value: unknown): Uint8Array {
  return new TextEncoder().encode(JSON.stringify({ data: value }));
}

describe("encodeMessage / decodeMessage", () => {
  it("round-trips a fully-populated message", () => {
    const original = emptyMessage({
      requestId: 42,
      type: BifrostMessageType.Mutation,
      query: "mutation { insert_users(input: {name: \"Alice\"}) { id } }",
      variablesJson: JSON.stringify({ name: "Alice", age: 30 }),
      payload: new Uint8Array([1, 2, 3, 4, 5]),
      errors: ["first", "second", "third"],
    });

    const decoded = decodeMessage(encodeMessage(original));

    expect(decoded.requestId).toBe(42);
    expect(decoded.type).toBe(BifrostMessageType.Mutation);
    expect(decoded.query).toBe(original.query);
    expect(decoded.variablesJson).toBe(original.variablesJson);
    expect(Array.from(decoded.payload)).toEqual([1, 2, 3, 4, 5]);
    expect(decoded.errors).toEqual(["first", "second", "third"]);
  });

  it("round-trips an empty message", () => {
    const decoded = decodeMessage(encodeMessage(emptyMessage()));
    expect(decoded).toEqual(emptyMessage());
  });

  it("round-trips chunk fields on a Chunk envelope", () => {
    const fragment = new Uint8Array([10, 20, 30, 40, 50]);
    const original = emptyMessage({
      requestId: 7,
      type: BifrostMessageType.Chunk,
      payload: fragment,
      chunkInfo: {
        sequence: 2,
        total: 5,
        offset: 128,
        totalBytes: 320,
        checksum: crc32(fragment),
      },
    });

    const decoded = decodeMessage(encodeMessage(original));

    expect(decoded.requestId).toBe(7);
    expect(decoded.type).toBe(BifrostMessageType.Chunk);
    expect(Array.from(decoded.payload)).toEqual([10, 20, 30, 40, 50]);
    expect(decoded.chunkInfo).toEqual({
      sequence: 2,
      total: 5,
      offset: 128,
      totalBytes: 320,
      checksum: crc32(fragment),
    });
  });

  it("round-trips an empty payload alongside other fields", () => {
    const decoded = decodeMessage(
      encodeMessage(
        emptyMessage({
          requestId: 7,
          query: "{ users { id } }",
        })
      )
    );
    expect(decoded.requestId).toBe(7);
    expect(decoded.query).toBe("{ users { id } }");
    expect(decoded.payload.length).toBe(0);
    expect(decoded.errors).toEqual([]);
  });

  it("round-trips multiple errors as a repeated field", () => {
    const decoded = decodeMessage(
      encodeMessage(
        emptyMessage({
          requestId: 1,
          type: BifrostMessageType.Error,
          errors: ["validation failed", "missing field: id", "row not found"],
        })
      )
    );
    expect(decoded.errors).toEqual([
      "validation failed",
      "missing field: id",
      "row not found",
    ]);
    expect(decoded.type).toBe(BifrostMessageType.Error);
  });

  it.each([
    BifrostMessageType.Query,
    BifrostMessageType.Mutation,
    BifrostMessageType.Result,
    BifrostMessageType.Error,
  ])("round-trips message type %i", (type) => {
    // requestId set to 1 so the type field actually serializes (default is Query/0)
    const decoded = decodeMessage(
      encodeMessage(emptyMessage({ requestId: 1, type }))
    );
    expect(decoded.type).toBe(type);
  });

  it("skips unknown fields", () => {
    // Manually construct a buffer containing field 99 (varint) followed by field 1.
    // Tag for field 99, wire type 0 (varint): (99 << 3) | 0 = 792 → varint encoding.
    const tag99 = 99 << 3;
    const tagBytes: number[] = [];
    let v = tag99;
    while (v >= 0x80) {
      tagBytes.push((v & 0x7f) | 0x80);
      v >>>= 7;
    }
    tagBytes.push(v);
    // Followed by varint value 0
    const unknownField = new Uint8Array([...tagBytes, 0]);

    // A normal encoded message with requestId=5
    const known = encodeMessage(emptyMessage({ requestId: 5 }));

    const combined = new Uint8Array(unknownField.length + known.length);
    combined.set(unknownField, 0);
    combined.set(known, unknownField.length);

    const decoded = decodeMessage(combined);
    expect(decoded.requestId).toBe(5);
  });

  it("decodes a server frame that writes the payload after every other field", () => {
    // The server encodes the payload last so it can send a large payload as a
    // second WebSocket fragment after the envelope, never copied into one frame.
    const payload = new Uint8Array(20_000).map((_, i) => (i * 7) & 0xff);
    const frame = new BinaryWriter()
      .tag(1, WireType.Varint).uint32(9)
      .tag(2, WireType.Varint).int32(BifrostMessageType.Chunk)
      .tag(6, WireType.LengthDelimited).string("warning")
      .tag(7, WireType.Varint).uint32(2)
      .tag(8, WireType.Varint).uint32(3)
      .tag(5, WireType.LengthDelimited).bytes(payload)
      .finish();

    const decoded = decodeMessage(frame);

    expect(decoded.requestId).toBe(9);
    expect(decoded.type).toBe(BifrostMessageType.Chunk);
    expect(decoded.errors).toEqual(["warning"]);
    expect(decoded.chunkInfo.sequence).toBe(2);
    expect(decoded.chunkInfo.total).toBe(3);
    expect(decoded.payload).toEqual(payload);
  });

  it("decodes wire field 14 as errorCodes, index for index with errors, keeping the empty entry", () => {
    // Built by field number, not through encodeMessage, so the test pins the
    // number the server (BifrostMessage.ErrorCodesTag) writes.
    const frame = new BinaryWriter()
      .tag(2, WireType.Varint).int32(BifrostMessageType.Result)
      .tag(6, WireType.LengthDelimited).string("denied")
      .tag(6, WireType.LengthDelimited).string("boom")
      .tag(14, WireType.LengthDelimited).string("ACCESS_DENIED")
      .tag(14, WireType.LengthDelimited).string("")
      .finish();

    const decoded = decodeMessage(frame);

    expect(decoded.errors).toEqual(["denied", "boom"]);
    expect(decoded.errorCodes).toEqual(["ACCESS_DENIED", ""]);
    expect(decoded.errorCode).toBe("");
  });

  it("decodes an old server's frame (no field 14) with empty errorCodes", () => {
    const frame = new BinaryWriter()
      .tag(2, WireType.Varint).int32(BifrostMessageType.Result)
      .tag(6, WireType.LengthDelimited).string("OPERATION_ID_REQUIRED: this write requires an operation id.")
      .finish();

    const decoded = decodeMessage(frame);

    expect(decoded.errors).toHaveLength(1);
    expect(decoded.errorCodes).toEqual([]);
  });

  it("encodes errorCodes as field 14", () => {
    const bytes = encodeMessage(emptyMessage({ errors: ["x"], errorCodes: ["ACCESS_DENIED"] }));
    const expected = new BinaryWriter()
      .tag(6, WireType.LengthDelimited).string("x")
      .tag(14, WireType.LengthDelimited).string("ACCESS_DENIED")
      .finish();
    expect(Array.from(bytes)).toEqual(Array.from(expected));
  });

  it("encodes operationId as field 15 and operationName as field 16", () => {
    const bytes = encodeMessage(
      emptyMessage({ type: BifrostMessageType.Mutation, operationId: "op-1", operationName: "Save" })
    );
    const expected = new BinaryWriter()
      .tag(2, WireType.Varint).int32(BifrostMessageType.Mutation)
      .tag(15, WireType.LengthDelimited).string("op-1")
      .tag(16, WireType.LengthDelimited).string("Save")
      .finish();
    expect(Array.from(bytes)).toEqual(Array.from(expected));
    const decoded = decodeMessage(bytes);
    expect(decoded.operationId).toBe("op-1");
    expect(decoded.operationName).toBe("Save");
  });

  it("writes an empty operationId (a blank id the server refuses) and no field 15 for none", () => {
    const empty = encodeMessage(emptyMessage({ operationId: "" }));
    expect(Array.from(empty)).toEqual(
      Array.from(new BinaryWriter().tag(15, WireType.LengthDelimited).string("").finish())
    );
    expect(decodeMessage(empty).operationId).toBe("");
    const none = encodeMessage(emptyMessage());
    expect(none.length).toBe(0);
    expect(decodeMessage(none).operationId).toBeUndefined();
  });
});

describe("BifrostBinaryClient", () => {
  let tracker: FakeWebSocketTracker;
  let client: BifrostBinaryClient;

  beforeEach(() => {
    tracker = createFakeWebSocketConstructor();
    client = new BifrostBinaryClient({
      url: TEST_URL,
      WebSocket: tracker.ctor,
      requestTimeoutMs: 5_000,
    });
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  describe("constructor", () => {
    it("throws if no WebSocket constructor is available", () => {
      const original = (
        globalThis as unknown as { WebSocket?: unknown }
      ).WebSocket;
      try {
        delete (globalThis as { WebSocket?: unknown }).WebSocket;
        expect(
          () => new BifrostBinaryClient({ url: TEST_URL })
        ).toThrowError(/No WebSocket implementation available/);
      } finally {
        if (original !== undefined) {
          (globalThis as { WebSocket?: unknown }).WebSocket = original;
        }
      }
    });

    it("forwards configured headers to the WebSocket constructor options", () => {
      const calls: Array<{ url: string; options?: unknown }> = [];
      class RecordingWs extends FakeWebSocket {
        constructor(url: string, _protocols?: unknown, options?: unknown) {
          super(url);
          calls.push({ url, options });
        }
      }
      const ctor = RecordingWs as unknown as {
        new (url: string): FakeWebSocket;
        readonly OPEN: number;
      };

      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: ctor,
        headers: { Authorization: "Bearer abc", "X-Api-Key": "k" },
      });
      void c.connect();

      expect(calls).toHaveLength(1);
      expect(calls[0]!.options).toEqual({
        headers: { Authorization: "Bearer abc", "X-Api-Key": "k" },
      });
    });

    it("omits the options argument when no headers are configured", () => {
      const calls: Array<{ options?: unknown }> = [];
      class RecordingWs extends FakeWebSocket {
        constructor(url: string, _protocols?: unknown, options?: unknown) {
          super(url);
          calls.push({ options });
        }
      }
      const ctor = RecordingWs as unknown as {
        new (url: string): FakeWebSocket;
        readonly OPEN: number;
      };

      const c = new BifrostBinaryClient({ url: TEST_URL, WebSocket: ctor });
      void c.connect();

      expect(calls).toHaveLength(1);
      expect(calls[0]!.options).toBeUndefined();
    });
  });

  describe("connect()", () => {
    it("resolves when onopen fires", async () => {
      const onOpen = vi.fn();
      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        onOpen,
      });

      const p = c.connect();
      expect(tracker.instances).toHaveLength(1);
      expect(tracker.last.binaryType).toBe("arraybuffer");
      expect(tracker.last.url).toBe(TEST_URL);

      tracker.last.simulateOpen();
      await expect(p).resolves.toBeUndefined();
      expect(onOpen).toHaveBeenCalledOnce();
      expect(c.connected).toBe(true);
    });

    it("rejects when onerror fires before the connection opens", async () => {
      const onError = vi.fn();
      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        onError,
      });

      const p = c.connect();
      tracker.last.simulateError();
      await expect(p).rejects.toThrowError("WebSocket connection failed");
      expect(onError).toHaveBeenCalledOnce();
      expect(c.connected).toBe(false);
    });

    it("resolves immediately when already connected", async () => {
      const p1 = client.connect();
      tracker.last.simulateOpen();
      await p1;

      // Second connect call should not create a new socket.
      const before = tracker.instances.length;
      await expect(client.connect()).resolves.toBeUndefined();
      expect(tracker.instances.length).toBe(before);
    });
  });

  describe("query() and mutate()", () => {
    beforeEach(async () => {
      const p = client.connect();
      tracker.last.simulateOpen();
      await p;
    });

    it("rejects query() when not connected", async () => {
      const fresh = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
      });
      await expect(fresh.query("{ x }")).rejects.toThrowError("Not connected");
    });

    it("carries an Idempotency-Key header (any case) as the frame's operation id", async () => {
      const ws = tracker.last;
      const pending = [
        client.mutate("mutation { a }", undefined, { headers: { "Idempotency-Key": "k-1" } }),
        client.mutate("mutation { b }", undefined, { headers: { "idempotency-key": "k-2" } }),
        client.query("{ c }", undefined, { operationId: "k-3", operationName: "C" }),
        client.query("{ d }"),
      ].map((p) => p.catch(() => undefined));

      const sent = ws.sentFrames.map((f) => decodeMessage(f));
      expect(sent.map((m) => m.operationId)).toEqual(["k-1", "k-2", "k-3", undefined]);
      expect(sent[2]!.operationName).toBe("C");
      client.close();
      await Promise.all(pending);
    });

    it("ignores the HTTP body-encoding headers an HTTP-shaped request carries", async () => {
      // @bifrostql/react adds Content-Type to every request it hands a transport;
      // refusing it would fail every request routed over binary.
      const ws = tracker.last;
      const pending = client
        .mutate("mutation { a }", undefined, {
          headers: { "Content-Type": "application/json", Accept: "application/json", "Idempotency-Key": "k-1" },
        })
        .catch(() => undefined);
      expect(ws.sentFrames).toHaveLength(1);
      expect(decodeMessage(ws.sentFrames[0]!).operationId).toBe("k-1");
      client.close();
      await pending;
    });

    it("still takes an AbortSignal as the third argument", async () => {
      const ws = tracker.last;
      const controller = new AbortController();
      const p = client.mutate("mutation { a }", undefined, controller.signal);
      controller.abort();
      await expect(p).rejects.toThrow(/aborted/);
      expect(decodeMessage(ws.sentFrames[0]!).operationId).toBeUndefined();
    });

    it("refuses a request header the binary wire cannot carry, sending nothing", async () => {
      const ws = tracker.last;
      await expect(
        client.mutate("mutation { a }", undefined, {
          headers: { "Idempotency-Key": "k-1", Authorization: "Bearer t" },
        })
      ).rejects.toThrow(/cannot carry the "Authorization" request header/);
      await expect(
        client.mutate("mutation { a }", undefined, {
          operationId: "k-1",
          headers: { "Idempotency-Key": "k-2" },
        })
      ).rejects.toThrow(/different values/);
      expect(ws.sentFrames).toHaveLength(0);
    });

    it("rejects the pending request when the response payload is not valid JSON", async () => {
      const ws = tracker.last;
      const promise = client.query("{ x }");
      const requestId = decodeMessage(ws.sentFrames[0]!).requestId;

      // A Result frame whose payload is malformed JSON. Before the fix the timer
      // was already cleared and the pending entry removed, so a throw from
      // JSON.parse left the promise hanging forever with no timeout to rescue it.
      const assertion = expect(promise).rejects.toThrowError(
        /Failed to parse response payload/
      );
      ws.receive(
        encodeMessage(
          emptyMessage({
            requestId,
            type: BifrostMessageType.Result,
            payload: new TextEncoder().encode("{ not valid json"),
          })
        )
      );

      await assertion;
      expect(client.pendingCount).toBe(0);
    });

    it("resolves each error's code from wire field 14, aligned with errors", async () => {
      const ws = tracker.last;
      const promise = client.query("{ documents { data { body } } }");
      const requestId = decodeMessage(ws.sentFrames[0]!).requestId;
      ws.receive(
        new BinaryWriter()
          .tag(1, WireType.Varint).uint32(requestId)
          .tag(2, WireType.Varint).int32(BifrostMessageType.Result)
          .tag(6, WireType.LengthDelimited).string("denied")
          .tag(6, WireType.LengthDelimited).string("boom")
          .tag(14, WireType.LengthDelimited).string("ACCESS_DENIED")
          .tag(14, WireType.LengthDelimited).string("")
          .finish()
      );

      const result = await promise;

      expect(result.errors).toEqual(["denied", "boom"]);
      expect(result.errorCodes).toEqual(["ACCESS_DENIED", ""]);
    });

    it("fills errorCodes with empty strings for an old server's frame", async () => {
      const ws = tracker.last;
      const promise = client.query("{ x }");
      const requestId = decodeMessage(ws.sentFrames[0]!).requestId;
      ws.receive(
        encodeMessage(
          emptyMessage({
            requestId,
            type: BifrostMessageType.Result,
            errors: ["first", "second"],
          })
        )
      );

      const result = await promise;

      expect(result.errorCodes).toEqual(["", ""]);
    });

    it("takes codes from the payload's extensions.code when only the envelope carries errors", async () => {
      const ws = tracker.last;
      const promise = client.query("{ x }");
      const requestId = decodeMessage(ws.sentFrames[0]!).requestId;
      ws.receive(
        encodeMessage(
          emptyMessage({
            requestId,
            type: BifrostMessageType.Result,
            payload: new TextEncoder().encode(
              JSON.stringify({
                data: { x: null },
                errors: [
                  { message: "denied", extensions: { code: "ACCESS_DENIED" } },
                  { message: "plain" },
                ],
              })
            ),
          })
        )
      );

      const result = await promise;

      expect(result.errors).toEqual(["denied", "plain"]);
      expect(result.errorCodes).toEqual(["ACCESS_DENIED", ""]);
    });

    it("resolves an empty errorCodes on success", async () => {
      const ws = tracker.last;
      const promise = client.query("{ x }");
      const requestId = decodeMessage(ws.sentFrames[0]!).requestId;
      ws.receive(
        encodeMessage(
          emptyMessage({ requestId, type: BifrostMessageType.Result, payload: jsonPayload({ x: 1 }) })
        )
      );
      const result = await promise;
      expect(result.errors).toEqual([]);
      expect(result.errorCodes).toEqual([]);
    });

    it("rejects with an AbortError and drops the pending entry when the signal fires", async () => {
      const controller = new AbortController();
      const promise = client.query("{ slow }", undefined, controller.signal);
      expect(client.pendingCount).toBe(1);

      const assertion = expect(promise).rejects.toMatchObject({ name: "AbortError" });
      controller.abort();

      await assertion;
      // The superseded request no longer occupies the pending map, so it can't
      // linger until the request timeout or replay on reconnect.
      expect(client.pendingCount).toBe(0);
    });

    it("rejects immediately without sending a frame when the signal is already aborted", async () => {
      const ws = tracker.last;
      const framesBefore = ws.sentFrames.length;
      const controller = new AbortController();
      controller.abort();

      await expect(
        client.query("{ x }", undefined, controller.signal)
      ).rejects.toMatchObject({ name: "AbortError" });
      expect(ws.sentFrames.length).toBe(framesBefore);
      expect(client.pendingCount).toBe(0);
    });

    it("encodes a query frame and uses requestId starting at 1", async () => {
      const ws = tracker.last;
      void client.query("{ users { id name } }", { limit: 10 });

      expect(ws.sentFrames).toHaveLength(1);
      const decoded = decodeMessage(ws.sentFrames[0]!);
      expect(decoded.requestId).toBe(1);
      expect(decoded.type).toBe(BifrostMessageType.Query);
      expect(decoded.query).toBe("{ users { id name } }");
      expect(decoded.variablesJson).toBe(JSON.stringify({ limit: 10 }));
      expect(decoded.payload.length).toBe(0);
      expect(decoded.errors).toEqual([]);
    });

    it("omits variablesJson when no variables are provided", async () => {
      const ws = tracker.last;
      void client.query("{ users { id } }");
      const decoded = decodeMessage(ws.sentFrames[0]!);
      expect(decoded.variablesJson).toBe("");
    });

    it("encodes a mutation frame with type=Mutation", async () => {
      const ws = tracker.last;
      void client.mutate("mutation { insert_users(input: {name: \"Bob\"}) { id } }");

      const decoded = decodeMessage(ws.sentFrames[0]!);
      expect(decoded.type).toBe(BifrostMessageType.Mutation);
      expect(decoded.requestId).toBe(1);
    });

    it("mutate() honors an abort signal like query() does", async () => {
      const controller = new AbortController();
      const promise = client.mutate(
        "mutation { doThing }",
        undefined,
        controller.signal
      );
      expect(client.pendingCount).toBe(1);

      const assertion = expect(promise).rejects.toMatchObject({
        name: "AbortError",
      });
      controller.abort();

      await assertion;
      expect(client.pendingCount).toBe(0);
    });

    it("uses monotonically increasing requestIds", async () => {
      const ws = tracker.last;
      void client.query("{ a { id } }");
      void client.query("{ b { id } }");
      void client.mutate("mutation { c { id } }");

      const ids = ws.sentFrames.map((f) => decodeMessage(f).requestId);
      expect(ids).toEqual([1, 2, 3]);
      expect(client.pendingCount).toBe(3);
    });

    it("resolves with parsed payload data and empty errors array", async () => {
      const ws = tracker.last;
      const promise = client.query("{ users { id } }");
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

      ws.receive(
        encodeMessage(
          emptyMessage({
            requestId: sentId,
            type: BifrostMessageType.Result,
            payload: jsonPayload({ users: [{ id: "u1" }] }),
          })
        )
      );

      const result = await promise;
      expect(result.errors).toEqual([]);
      expect(result.data).toEqual({ users: [{ id: "u1" }] });
      expect(client.pendingCount).toBe(0);
    });

    it("resolves with null data when payload is empty", async () => {
      const ws = tracker.last;
      const promise = client.query("{ noop }");
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

      ws.receive(
        encodeMessage(
          emptyMessage({
            requestId: sentId,
            type: BifrostMessageType.Result,
          })
        )
      );

      const result = await promise;
      expect(result.data).toBeNull();
      expect(result.errors).toEqual([]);
    });

    it("surfaces server errors in the errors array", async () => {
      const ws = tracker.last;
      const promise = client.query("{ broken }");
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

      ws.receive(
        encodeMessage(
          emptyMessage({
            requestId: sentId,
            type: BifrostMessageType.Error,
            errors: ["syntax error", "unexpected token"],
          })
        )
      );

      const result = await promise;
      expect(result.data).toBeNull();
      expect(result.errors).toEqual(["syntax error", "unexpected token"]);
      expect(client.pendingCount).toBe(0);
    });

    it("multiplexes: two in-flight requests resolve in arbitrary order", async () => {
      const ws = tracker.last;
      const p1 = client.query("{ a }");
      const p2 = client.query("{ b }");

      const id1 = decodeMessage(ws.sentFrames[0]!).requestId;
      const id2 = decodeMessage(ws.sentFrames[1]!).requestId;
      expect(id1).toBe(1);
      expect(id2).toBe(2);
      expect(client.pendingCount).toBe(2);

      // Respond to second request first.
      ws.receive(
        encodeMessage(
          emptyMessage({
            requestId: id2,
            type: BifrostMessageType.Result,
            payload: jsonPayload({ tag: "second" }),
          })
        )
      );

      // Then the first.
      ws.receive(
        encodeMessage(
          emptyMessage({
            requestId: id1,
            type: BifrostMessageType.Result,
            payload: jsonPayload({ tag: "first" }),
          })
        )
      );

      const [r1, r2] = await Promise.all([p1, p2]);
      expect(r1.data).toEqual({ tag: "first" });
      expect(r2.data).toEqual({ tag: "second" });
      expect(client.pendingCount).toBe(0);
    });

    describe("concurrency cap", () => {
      function sentIds(ws: FakeWebSocket): number[] {
        return ws.sentFrames
          .map((f) => decodeMessage(f))
          .filter(
            (m) =>
              m.type === BifrostMessageType.Query ||
              m.type === BifrostMessageType.Mutation
          )
          .map((m) => m.requestId);
      }

      function answer(ws: FakeWebSocket, requestId: number, data: unknown): void {
        ws.receive(
          encodeMessage(
            emptyMessage({
              requestId,
              type: BifrostMessageType.Result,
              payload: jsonPayload(data),
            })
          )
        );
      }

      function refuse(ws: FakeWebSocket, requestId: number): void {
        // The text is deliberately not the server's: the client must act on
        // the code alone.
        ws.receive(
          encodeMessage(
            emptyMessage({
              requestId,
              type: BifrostMessageType.Error,
              errorCode: BinaryErrorCode.TooManyConcurrentRequests,
              errors: ["reworded refusal"],
            })
          )
        );
      }

      it("sends at most 16 requests at once and the 17th when one completes", async () => {
        const ws = tracker.last;
        const promises = Array.from(
          { length: MAX_CONCURRENT_REQUESTS_PER_CONNECTION + 1 },
          (_, i) => client.query(`{ q${i} }`)
        );
        expect(sentIds(ws)).toHaveLength(MAX_CONCURRENT_REQUESTS_PER_CONNECTION);
        expect(client.queuedCount).toBe(1);

        answer(ws, 1, { n: 1 });
        expect(sentIds(ws)).toHaveLength(MAX_CONCURRENT_REQUESTS_PER_CONNECTION + 1);
        expect(sentIds(ws).at(-1)).toBe(MAX_CONCURRENT_REQUESTS_PER_CONNECTION + 1);
        expect(client.queuedCount).toBe(0);

        for (let id = 2; id <= MAX_CONCURRENT_REQUESTS_PER_CONNECTION + 1; id++) {
          answer(ws, id, { n: id });
        }
        const results = await Promise.all(promises);
        expect(results.every((r) => r.errors.length === 0)).toBe(true);
        expect(results.at(-1)!.data).toEqual({
          n: MAX_CONCURRENT_REQUESTS_PER_CONNECTION + 1,
        });
      });

      it("counts streams against the cap and frees their slot on the final frame", async () => {
        const ws = tracker.last;
        const stream = client.stream("{ s }");
        for (let i = 1; i < MAX_CONCURRENT_REQUESTS_PER_CONNECTION; i++) {
          void client.query(`{ q${i} }`).catch(() => {});
        }
        const queued = client.query("{ last }");
        expect(sentIds(ws)).toHaveLength(MAX_CONCURRENT_REQUESTS_PER_CONNECTION);

        answer(ws, 1, { s: true }); // the stream's single-frame response
        expect(sentIds(ws)).toHaveLength(MAX_CONCURRENT_REQUESTS_PER_CONNECTION + 1);
        expect((await stream.next()).done).toBe(false);

        const lastId = MAX_CONCURRENT_REQUESTS_PER_CONNECTION + 1;
        answer(ws, lastId, { ok: true });
        await expect(queued).resolves.toMatchObject({ data: { ok: true } });
        client.close();
      });

      it("keeps an aborted request's slot until the server's response ends", async () => {
        const ws = tracker.last;
        const controller = new AbortController();
        const aborted = client.query("{ slow }", undefined, controller.signal);
        for (let i = 1; i < MAX_CONCURRENT_REQUESTS_PER_CONNECTION; i++) {
          void client.query(`{ q${i} }`).catch(() => {});
        }
        void client.query("{ waiting }").catch(() => {});
        expect(sentIds(ws)).toHaveLength(MAX_CONCURRENT_REQUESTS_PER_CONNECTION);

        // The server has no cancel frame and keeps running request 1.
        controller.abort();
        await expect(aborted).rejects.toThrowError(/aborted/);
        expect(sentIds(ws)).toHaveLength(MAX_CONCURRENT_REQUESTS_PER_CONNECTION);

        answer(ws, 1, { late: true });
        expect(sentIds(ws)).toHaveLength(MAX_CONCURRENT_REQUESTS_PER_CONNECTION + 1);
        client.close();
      });

      it("never sends a request aborted while it waited in the queue", async () => {
        const ws = tracker.last;
        for (let i = 0; i < MAX_CONCURRENT_REQUESTS_PER_CONNECTION; i++) {
          void client.query(`{ q${i} }`).catch(() => {});
        }
        const controller = new AbortController();
        const queued = client.query("{ queued }", undefined, controller.signal);
        const after = client.query("{ after }");
        controller.abort();
        await expect(queued).rejects.toThrowError(/aborted/);

        answer(ws, 1, {});
        const ids = sentIds(ws);
        expect(ids).toHaveLength(MAX_CONCURRENT_REQUESTS_PER_CONNECTION + 1);
        expect(ids).not.toContain(MAX_CONCURRENT_REQUESTS_PER_CONNECTION + 1);
        expect(ids.at(-1)).toBe(MAX_CONCURRENT_REQUESTS_PER_CONNECTION + 2);

        answer(ws, MAX_CONCURRENT_REQUESTS_PER_CONNECTION + 2, { ok: 1 });
        await expect(after).resolves.toMatchObject({ data: { ok: 1 } });
        client.close();
      });

      it("resends a request the server refused for concurrency when another one ends", async () => {
        const ws = tracker.last;
        const first = client.query("{ first }");
        const refused = client.query("{ refused }");

        refuse(ws, 2);
        expect(client.queuedCount).toBe(1);
        expect(sentIds(ws)).toEqual([1, 2]);

        answer(ws, 1, { first: true });
        await first;
        expect(sentIds(ws)).toEqual([1, 2, 2]);

        answer(ws, 2, { refused: false });
        await expect(refused).resolves.toEqual({
          data: { refused: false },
          errors: [],
          errorCodes: [],
        });
      });

      it("resends a refused request after a short pause when nothing else is on the wire", async () => {
        vi.useFakeTimers();
        const ws = tracker.last;
        const refused = client.query("{ refused }");

        refuse(ws, 1);
        expect(sentIds(ws)).toEqual([1]);
        await vi.advanceTimersByTimeAsync(10);
        expect(sentIds(ws)).toEqual([1, 1]);

        answer(ws, 1, { ok: true });
        await expect(refused).resolves.toMatchObject({ data: { ok: true } });
      });

      it("reports an Error frame that is not a concurrency refusal", async () => {
        const ws = tracker.last;
        const p = client.query("{ a }");
        ws.receive(
          encodeMessage(
            emptyMessage({
              requestId: 1,
              type: BifrostMessageType.Error,
              errorCode: BinaryErrorCode.RequestIdInFlight,
              errors: ["Request id 1 is already in flight on this connection."],
            })
          )
        );
        await expect(p).resolves.toEqual({
          data: null,
          errors: ["Request id 1 is already in flight on this connection."],
          errorCodes: [""],
        });
        expect(sentIds(ws)).toEqual([1]);
      });

      it("reports an uncoded Error frame whose text reads like a refusal", async () => {
        // The refusal is recognized by its code only; text matching is gone.
        const ws = tracker.last;
        const p = client.query("{ a }");
        const text = `Too many concurrent requests: a connection runs at most ${MAX_CONCURRENT_REQUESTS_PER_CONNECTION} at once. Resend this request when one completes.`;
        ws.receive(
          encodeMessage(
            emptyMessage({
              requestId: 1,
              type: BifrostMessageType.Error,
              errors: [text],
            })
          )
        );
        await expect(p).resolves.toEqual({ data: null, errors: [text], errorCodes: [""] });
        expect(client.queuedCount).toBe(0);
        expect(sentIds(ws)).toEqual([1]);
      });
    });

    it("ignores response frames with unknown requestId", async () => {
      const ws = tracker.last;
      const promise = client.query("{ a }");
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

      // Wrong requestId — should be silently ignored.
      ws.receive(
        encodeMessage(
          emptyMessage({
            requestId: sentId + 999,
            type: BifrostMessageType.Result,
            payload: jsonPayload({ ignored: true }),
          })
        )
      );
      expect(client.pendingCount).toBe(1);

      // Correct response still resolves.
      ws.receive(
        encodeMessage(
          emptyMessage({
            requestId: sentId,
            type: BifrostMessageType.Result,
            payload: jsonPayload({ ok: true }),
          })
        )
      );

      const result = await promise;
      expect(result.data).toEqual({ ok: true });
    });

    it("forwards decode errors to onError without affecting pending requests", async () => {
      const onError = vi.fn();
      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        onError,
      });
      const cp = c.connect();
      tracker.last.simulateOpen();
      await cp;

      const ws = tracker.last;
      void c.query("{ x }");

      // Bytes containing a tag with field 1 (request_id, varint) but no value
      // following — the BinaryReader will throw when it tries to read the varint
      // past the end of the buffer.
      const tagOnly = new Uint8Array([(1 << 3) | 0]); // tag for field 1, wire type 0
      ws.receive(tagOnly);

      expect(onError).toHaveBeenCalledOnce();
      expect(c.pendingCount).toBe(1); // pending request not affected
    });
  });

  describe("mutation replay safety after reconnect", () => {
    it("rejects an interrupted mutation instead of re-sending it (at-most-once)", async () => {
      vi.useFakeTimers();
      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        autoReconnect: true,
        // Constant, deterministic backoff so the reconnect timer is trivial to fire.
        backoff: { nextDelayMs: () => 10, reset: () => {} },
      });
      const cp = c.connect();
      tracker.last.simulateOpen();
      await cp;

      const firstWs = tracker.last;
      const mutationPromise = c.mutate("mutation { doThing }");
      expect(firstWs.sentFrames).toHaveLength(1); // original mutation sent exactly once

      const assertion = expect(mutationPromise).rejects.toThrowError(
        /was not automatically retried to avoid double execution/
      );

      // Abnormal drop with the mutation still pending → the client reconnects.
      firstWs.simulateClose(1006, "abnormal");
      await vi.advanceTimersByTimeAsync(10); // fire the backoff timer → fresh socket
      const secondWs = tracker.last;
      expect(secondWs).not.toBe(firstWs);
      secondWs.simulateOpen();
      await vi.advanceTimersByTimeAsync(0); // let the reconnect-success replay run

      await assertion;
      // The mutation must NOT be replayed on the fresh socket — re-sending could
      // apply a non-idempotent mutation twice.
      expect(secondWs.sentFrames).toHaveLength(0);
      c.close();
    });
  });

  describe("reconnect on idle abnormal close", () => {
    it("reconnects after an abnormal close even with no pending/streaming requests", async () => {
      vi.useFakeTimers();
      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        autoReconnect: true,
        backoff: { nextDelayMs: () => 10, reset: () => {} },
      });
      const cp = c.connect();
      tracker.last.simulateOpen();
      await cp;

      const firstWs = tracker.last;
      expect(c.pendingCount).toBe(0); // nothing in flight — the connection is idle

      // Abnormal drop on an idle socket must still schedule a reconnect.
      firstWs.simulateClose(1006, "abnormal");
      await vi.advanceTimersByTimeAsync(10); // fire the backoff timer → fresh socket
      const secondWs = tracker.last;
      expect(secondWs).not.toBe(firstWs);
      secondWs.simulateOpen();
      await vi.advanceTimersByTimeAsync(0);

      expect(c.connected).toBe(true);
      c.close();
    });
  });

  describe("synchronous send failure", () => {
    it("cleans up pending state when ws.send throws synchronously", async () => {
      vi.useFakeTimers();
      const instances: FakeWebSocket[] = [];
      class ThrowingWs extends FakeWebSocket {
        constructor(url: string) {
          super(url);
          instances.push(this);
        }
        override send(data: Uint8Array | ArrayBuffer): void {
          if (this.readyState !== FakeWebSocketReadyState.OPEN) {
            super.send(data);
            return;
          }
          throw new Error("socket exploded");
        }
      }
      const ctor = ThrowingWs as unknown as {
        new (url: string): FakeWebSocket;
        readonly OPEN: number;
      };

      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: ctor,
        autoReconnect: false,
        requestTimeoutMs: 5_000,
      });
      const cp = c.connect();
      instances[0]!.simulateOpen();
      await cp;

      const controller = new AbortController();
      await expect(
        c.query("{ x }", undefined, controller.signal)
      ).rejects.toThrowError("socket exploded");

      // The pending entry + timer were removed (no leak, no hang).
      expect(c.pendingCount).toBe(0);

      // The abort listener was detached and the timer cleared: neither a late
      // abort nor advancing past the timeout produces further state changes.
      controller.abort();
      await vi.advanceTimersByTimeAsync(5_000);
      expect(c.pendingCount).toBe(0);

      c.close();
    });
  });

  describe("timeout", () => {
    beforeEach(async () => {
      vi.useFakeTimers();
      const p = client.connect();
      tracker.last.simulateOpen();
      await p;
    });

    it("rejects pending request after requestTimeoutMs and clears pendingCount", async () => {
      const promise = client.query("{ slow }");
      expect(client.pendingCount).toBe(1);

      const assertion = expect(promise).rejects.toThrowError(
        /Request 1 timed out/
      );
      await vi.advanceTimersByTimeAsync(5_000);
      await assertion;

      expect(client.pendingCount).toBe(0);
    });

    it("only the timed-out request rejects when others are still in flight", async () => {
      const slow = client.query("{ slow }");
      // Advance partway, then start a second request with a fresh timer.
      await vi.advanceTimersByTimeAsync(2_000);
      const fast = client.query("{ fast }");

      // Respond to the fast request immediately.
      const ws = tracker.last;
      const fastId = decodeMessage(ws.sentFrames[1]!).requestId;
      ws.receive(
        encodeMessage(
          emptyMessage({
            requestId: fastId,
            type: BifrostMessageType.Result,
            payload: jsonPayload({ done: true }),
          })
        )
      );
      await expect(fast).resolves.toMatchObject({ data: { done: true } });

      // Now expire the slow request.
      const slowAssertion = expect(slow).rejects.toThrowError(/timed out/);
      await vi.advanceTimersByTimeAsync(3_000);
      await slowAssertion;
      expect(client.pendingCount).toBe(0);
    });
  });

  describe("close()", () => {
    beforeEach(async () => {
      const p = client.connect();
      tracker.last.simulateOpen();
      await p;
    });

    it("rejects all pending requests when the connection closes", async () => {
      const p1 = client.query("{ a }");
      const p2 = client.query("{ b }");
      expect(client.pendingCount).toBe(2);

      const a1 = expect(p1).rejects.toThrowError(/Connection closed/);
      const a2 = expect(p2).rejects.toThrowError(/Connection closed/);

      client.close();
      await Promise.all([a1, a2]);

      expect(client.pendingCount).toBe(0);
      expect(client.connected).toBe(false);
      expect(tracker.last.closeCalls).toEqual([
        { code: 1000, reason: "Client closed" },
      ]);
    });

    it("rejects pending requests when the server initiates close (autoReconnect disabled)", async () => {
      // With autoReconnect disabled the abnormal close is terminal: pending
      // requests reject immediately. The autoReconnect path is covered in
      // reconnect.test.ts.
      const noReconnect = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        autoReconnect: false,
      });
      const cp = noReconnect.connect();
      tracker.last.simulateOpen();
      await cp;

      const p = noReconnect.query("{ a }");
      const assertion = expect(p).rejects.toThrowError(
        /Connection closed: 1011 server error/
      );
      tracker.last.simulateClose(1011, "server error");
      await assertion;
      expect(noReconnect.pendingCount).toBe(0);
    });

    it("invokes the onClose callback with code and reason on a normal close", async () => {
      const onClose = vi.fn();
      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        onClose,
        autoReconnect: false,
      });
      const cp = c.connect();
      tracker.last.simulateOpen();
      await cp;

      tracker.last.simulateClose(1006, "abnormal");
      expect(onClose).toHaveBeenCalledWith(1006, "abnormal");
    });

    it("is a no-op when called with no active connection", () => {
      const fresh = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
      });
      expect(() => fresh.close()).not.toThrow();
    });
  });

  describe("chunked responses", () => {
    /**
     * Build the raw bytes the server would emit for a chunked Result by
     * mirroring ChunkSender.SplitIntoChunks: serialize the inner Result, slice
     * the bytes into N fragments, wrap each fragment in a Chunk-typed
     * BifrostMessage with the right offset/sequence/checksum metadata.
     */
    function buildChunkFrames(
      requestId: number,
      inner: BifrostMessage,
      chunkSize: number
    ): Uint8Array[] {
      const serialized = encodeMessage(inner);
      const totalBytes = serialized.length;
      const total = Math.ceil(totalBytes / chunkSize);
      const frames: Uint8Array[] = [];
      for (let i = 0; i < total; i++) {
        const offset = i * chunkSize;
        const length = Math.min(chunkSize, totalBytes - offset);
        const fragment = serialized.slice(offset, offset + length);
        frames.push(
          encodeMessage(
            emptyMessage({
              requestId,
              type: BifrostMessageType.Chunk,
              payload: fragment,
              chunkInfo: {
                sequence: i,
                total,
                offset,
                totalBytes,
                checksum: crc32(fragment),
              },
            })
          )
        );
      }
      return frames;
    }

    type ChunkProgressFn = (
      requestId: number,
      received: number,
      total: number
    ) => void;
    let onChunkProgress: ReturnType<typeof vi.fn<ChunkProgressFn>>;
    let chunkedClient: BifrostBinaryClient;

    beforeEach(async () => {
      onChunkProgress = vi.fn<ChunkProgressFn>();
      chunkedClient = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        onChunkProgress,
      });
      const p = chunkedClient.connect();
      tracker.last.simulateOpen();
      await p;
    });

    it("reassembles a 3-chunk response delivered in order", async () => {
      const ws = tracker.last;
      const promise = chunkedClient.query("{ big }");
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

      const inner = emptyMessage({
        requestId: sentId,
        type: BifrostMessageType.Result,
        payload: jsonPayload({ rows: ["a", "b", "c"], n: 3 }),
      });
      const frames = buildChunkFrames(sentId, inner, 8);
      expect(frames.length).toBeGreaterThanOrEqual(3);

      for (const frame of frames) {
        ws.receive(frame);
      }

      const result = await promise;
      expect(result.errors).toEqual([]);
      expect(result.data).toEqual({ rows: ["a", "b", "c"], n: 3 });
      expect(onChunkProgress).toHaveBeenCalledTimes(frames.length);
      const counts = onChunkProgress.mock.calls.map((c) => c[1] as number);
      expect(counts).toEqual(counts.slice().sort((a, b) => a - b));
      expect(counts[counts.length - 1]).toBe(frames.length);
      expect(chunkedClient.pendingCount).toBe(0);
    });

    it("reassembles a chunked response delivered out of order", async () => {
      const ws = tracker.last;
      const promise = chunkedClient.query("{ big }");
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

      const inner = emptyMessage({
        requestId: sentId,
        type: BifrostMessageType.Result,
        payload: jsonPayload({ ordered: false, value: 42 }),
      });
      const frames = buildChunkFrames(sentId, inner, 7);
      expect(frames.length).toBeGreaterThanOrEqual(3);

      // Reverse delivery
      for (let i = frames.length - 1; i >= 0; i--) {
        ws.receive(frames[i]!);
      }

      const result = await promise;
      expect(result.data).toEqual({ ordered: false, value: 42 });
      expect(chunkedClient.pendingCount).toBe(0);
    });

    it("rejects pending request when a chunk has a bad checksum", async () => {
      const ws = tracker.last;
      const promise = chunkedClient.query("{ big }");
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

      const inner = emptyMessage({
        requestId: sentId,
        type: BifrostMessageType.Result,
        payload: jsonPayload({ x: 1 }),
      });
      const frames = buildChunkFrames(sentId, inner, 6);
      // Corrupt the second frame: re-encode with a bogus checksum.
      const decoded = decodeMessage(frames[1]!);
      decoded.chunkInfo.checksum = (decoded.chunkInfo.checksum ^ 0xffffffff) >>> 0;
      const corrupted = encodeMessage(decoded);

      const assertion = expect(promise).rejects.toThrowError(/CRC32 mismatch/);
      ws.receive(frames[0]!);
      ws.receive(corrupted);
      await assertion;
      expect(chunkedClient.pendingCount).toBe(0);
    });

    it("forwards onError when a chunk arrives for an unknown requestId", async () => {
      const onError = vi.fn();
      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        onError,
      });
      const p = c.connect();
      tracker.last.simulateOpen();
      await p;

      const ws = tracker.last;
      const stray = encodeMessage(
        emptyMessage({
          requestId: 9999,
          type: BifrostMessageType.Chunk,
          payload: new Uint8Array([1, 2, 3]),
          chunkInfo: {
            sequence: 0,
            total: 2,
            offset: 0,
            totalBytes: 6,
            checksum: crc32(new Uint8Array([1, 2, 3])),
          },
        })
      );
      ws.receive(stray);

      expect(onError).toHaveBeenCalledOnce();
      expect(onError.mock.calls[0]![0]).toBeInstanceOf(Error);
      expect((onError.mock.calls[0]![0] as Error).message).toMatch(
        /unknown requestId 9999/
      );
    });

    it("silently drops late chunks for an aborted request instead of spraying onError", async () => {
      const onError = vi.fn();
      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        onError,
      });
      const p = c.connect();
      tracker.last.simulateOpen();
      await p;

      const ws = tracker.last;
      const controller = new AbortController();
      const promise = c.query("{ big }", undefined, controller.signal);
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

      const inner = emptyMessage({
        requestId: sentId,
        type: BifrostMessageType.Result,
        payload: jsonPayload({ rows: ["a", "b", "c", "d"], n: 4 }),
      });
      const frames = buildChunkFrames(sentId, inner, 8);
      expect(frames.length).toBeGreaterThanOrEqual(3);

      // First chunk arrives, then the caller aborts mid-transfer.
      ws.receive(frames[0]!);
      const assertion = expect(promise).rejects.toMatchObject({
        name: "AbortError",
      });
      controller.abort();
      await assertion;
      expect(c.pendingCount).toBe(0);

      // The protocol has no cancel frame, so the server keeps streaming. The
      // remaining chunks (including the final one) must be dropped silently —
      // they are expected traffic for a client-side abort, not protocol bugs.
      for (let i = 1; i < frames.length; i++) {
        ws.receive(frames[i]!);
      }
      expect(onError).not.toHaveBeenCalled();

      // The final chunk cleared the tombstone: a further stray chunk for the
      // same id is a genuine anomaly again and surfaces through onError.
      ws.receive(frames[1]!);
      expect(onError).toHaveBeenCalledOnce();
      expect((onError.mock.calls[0]![0] as Error).message).toMatch(
        /unknown requestId/
      );

      c.close();
    });

    it("keeps the abort tombstone when a stray chunk declares total === 0", async () => {
      // `isChunkedFrame` normally gates the dispatch path on total > 0, so a
      // total === 0 frame never reaches handleChunkedFrame through onmessage.
      // handleChunkedFrame must still not trust such a frame as the FINAL chunk:
      // `sequence + 1 >= total` is satisfied by (0 + 1 >= 0), so without the
      // `total > 0` guard the very first late chunk would delete the tombstone
      // and every following chunk would fall through to the un-acked
      // unknown-requestId path — re-stalling the server's send window.
      const onError = vi.fn();
      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        onError,
      });
      const p = c.connect();
      tracker.last.simulateOpen();
      await p;

      const ws = tracker.last;
      const controller = new AbortController();
      const promise = c.query("{ big }", undefined, controller.signal);
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

      const inner = emptyMessage({
        requestId: sentId,
        type: BifrostMessageType.Result,
        payload: jsonPayload({ rows: ["a", "b", "c", "d"], n: 4 }),
      });
      const frames = buildChunkFrames(sentId, inner, 8);
      expect(frames.length).toBeGreaterThanOrEqual(3);

      // First chunk arrives, then the caller aborts mid-transfer, tombstoning id.
      ws.receive(frames[0]!);
      const assertion = expect(promise).rejects.toMatchObject({
        name: "AbortError",
      });
      controller.abort();
      await assertion;

      const sentBefore = ws.sentFrames.length;
      const clientInternals = c as unknown as {
        handleChunkedFrame(chunk: BifrostMessage): void;
        abortedRequests: Set<number>;
      };
      const strayZeroTotal = emptyMessage({
        requestId: sentId,
        type: BifrostMessageType.Chunk,
        payload: new Uint8Array([1, 2, 3]),
        chunkInfo: {
          sequence: 0,
          total: 0,
          offset: 0,
          totalBytes: 0,
          checksum: crc32(new Uint8Array([1, 2, 3])),
        },
      });

      // A total === 0 frame is acked (so the server window keeps moving) but must
      // NOT be treated as final: the tombstone has to survive so the genuine
      // late chunks that follow stay on the silent ack-and-drop path.
      clientInternals.handleChunkedFrame(strayZeroTotal);
      expect(clientInternals.abortedRequests.has(sentId)).toBe(true);
      expect(onError).not.toHaveBeenCalled();
      const acked = ws.sentFrames
        .slice(sentBefore)
        .map((f) => decodeMessage(f))
        .filter((m) => m.type === BifrostMessageType.ChunkAck);
      expect(acked).toHaveLength(1);

      // The remaining real chunks are still silently ack-and-dropped, and the
      // genuine final chunk (with a real total) finally clears the tombstone.
      for (let i = 1; i < frames.length; i++) {
        ws.receive(frames[i]!);
      }
      expect(onError).not.toHaveBeenCalled();
      expect(clientInternals.abortedRequests.has(sentId)).toBe(false);

      c.close();
    });

    it("drops the reassembler and tombstones the id when a chunked request times out", async () => {
      vi.useFakeTimers();
      const onError = vi.fn();
      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        onError,
        requestTimeoutMs: 5_000,
      });
      const cp = c.connect();
      tracker.last.simulateOpen();
      await cp;
      const ws = tracker.last;

      const promise = c.query("{ big }");
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;
      const inner = emptyMessage({
        requestId: sentId,
        type: BifrostMessageType.Result,
        payload: jsonPayload({ rows: ["a", "b", "c", "d", "e"], n: 5 }),
      });
      const frames = buildChunkFrames(sentId, inner, 8);
      expect(frames.length).toBeGreaterThanOrEqual(3);

      // The first chunk arrives (allocating a reassembler), then the request
      // times out before the remaining chunks land.
      ws.receive(frames[0]!);
      const assertion = expect(promise).rejects.toThrowError(/timed out/);
      await vi.advanceTimersByTimeAsync(5_000);
      await assertion;
      expect(c.pendingCount).toBe(0);

      // The server has no cancel frame and keeps streaming. Before the fix the
      // timeout only deleted the pending entry, so the reassembler lingered and
      // every late chunk fell through to the unknown-requestId branch — spraying
      // onError AND never acking, stalling the server's send window. Now they are
      // silently ack-and-dropped like the abort path.
      for (let i = 1; i < frames.length; i++) {
        ws.receive(frames[i]!);
      }
      expect(onError).not.toHaveBeenCalled();

      // Every chunk (the pre-timeout one and the ack-and-dropped tail) was acked.
      const acks = ws.sentFrames
        .map((f) => decodeMessage(f))
        .filter((m) => m.type === BifrostMessageType.ChunkAck);
      expect(acks.map((a) => a.chunkInfo.sequence)).toEqual(
        frames.map((_, i) => i)
      );

      // The final chunk cleared the tombstone: a further stray chunk is an
      // anomaly again and surfaces through onError.
      ws.receive(frames[1]!);
      expect(onError).toHaveBeenCalledOnce();
      expect((onError.mock.calls[0]![0] as Error).message).toMatch(
        /unknown requestId/
      );

      c.close();
    });

    it("rejects a chunked response with an oversized totalBytes header and keeps dispatch alive", async () => {
      const ws = tracker.last;
      const promise = chunkedClient.query("{ big }");
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

      // A garbage/malicious header declaring an 8 GB response. Before the fix
      // `new Uint8Array(totalBytes)` threw synchronously OUTSIDE the addChunk
      // try/catch, escaping through onmessage (crashing Node's ws dispatch)
      // while the pending promise hung until its timeout.
      const fragment = new Uint8Array([1, 2, 3]);
      const assertion = expect(promise).rejects.toThrowError(
        /exceeding the configured maximum/
      );
      ws.receive(
        encodeMessage(
          emptyMessage({
            requestId: sentId,
            type: BifrostMessageType.Chunk,
            payload: fragment,
            chunkInfo: {
              sequence: 0,
              total: 2,
              offset: 0,
              totalBytes: 8 * 1024 * 1024 * 1024,
              checksum: crc32(fragment),
            },
          })
        )
      );
      await assertion;
      expect(chunkedClient.pendingCount).toBe(0);

      // The dispatch loop survived: a follow-up query on the same socket
      // resolves normally.
      const followup = chunkedClient.query("{ ok }");
      const followupId = decodeMessage(
        ws.sentFrames[ws.sentFrames.length - 1]!
      ).requestId;
      ws.receive(
        encodeMessage(
          emptyMessage({
            requestId: followupId,
            type: BifrostMessageType.Result,
            payload: jsonPayload({ alive: true }),
          })
        )
      );
      await expect(followup).resolves.toMatchObject({ data: { alive: true } });
    });

    it("honors a custom maxChunkedResponseBytes limit", async () => {
      const tiny = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        maxChunkedResponseBytes: 16,
      });
      const p = tiny.connect();
      tracker.last.simulateOpen();
      await p;

      const ws = tracker.last;
      const promise = tiny.query("{ big }");
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

      const inner = emptyMessage({
        requestId: sentId,
        type: BifrostMessageType.Result,
        payload: jsonPayload({ rows: ["a", "b", "c"] }),
      });
      const frames = buildChunkFrames(sentId, inner, 8);
      const assertion = expect(promise).rejects.toThrowError(
        /exceeding the configured maximum of 16 bytes/
      );
      ws.receive(frames[0]!);
      await assertion;
      expect(tiny.pendingCount).toBe(0);
      tiny.close();
    });

    it("surfaces a garbage totalBytes varint via onError without throwing out of the ws listener", async () => {
      const onError = vi.fn();
      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        onError,
      });
      const p = c.connect();
      tracker.last.simulateOpen();
      await p;
      const ws = tracker.last;

      const promise = c.query("{ x }");
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

      // Hand-craft a frame whose total_bytes (field 10, varint) is 2^60 —
      // beyond Number.MAX_SAFE_INTEGER, so decodeMessage throws. The client
      // must route that through onError, not let it escape the raw
      // 'message' listener (which crashes the process on Node's ws).
      const varint = (n: bigint): number[] => {
        const out: number[] = [];
        while (n >= 0x80n) {
          out.push(Number(n & 0x7fn) | 0x80);
          n >>= 7n;
        }
        out.push(Number(n));
        return out;
      };
      const garbage = new Uint8Array([
        (1 << 3) | 0, sentId, // field 1: request_id
        (2 << 3) | 0, BifrostMessageType.Chunk, // field 2: type
        (8 << 3) | 0, 2, // field 8: chunk_total = 2
        (10 << 3) | 0, ...varint(1n << 60n), // field 10: total_bytes = 2^60
      ]);
      expect(() => ws.receive(garbage)).not.toThrow();
      expect(onError).toHaveBeenCalledOnce();
      expect((onError.mock.calls[0]![0] as Error).message).toMatch(
        /MAX_SAFE_INTEGER/
      );

      // Dispatch is still alive: the pending query resolves on a valid frame.
      ws.receive(
        encodeMessage(
          emptyMessage({
            requestId: sentId,
            type: BifrostMessageType.Result,
            payload: jsonPayload({ alive: true }),
          })
        )
      );
      await expect(promise).resolves.toMatchObject({ data: { alive: true } });
      c.close();
    });

    it("sends a ChunkAck for every received chunk so the server's ack window advances", async () => {
      const ws = tracker.last;
      const promise = chunkedClient.query("{ big }");
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

      const inner = emptyMessage({
        requestId: sentId,
        type: BifrostMessageType.Result,
        payload: jsonPayload({ rows: "x".repeat(120), n: 12 }),
      });
      const frames = buildChunkFrames(sentId, inner, 8);
      // More chunks than the server's default ack window (8): without acks the
      // server's ChunkTransfer would pause the transfer for good.
      expect(frames.length).toBeGreaterThan(8);

      for (const frame of frames) {
        ws.receive(frame);
      }

      // Full response still assembles...
      const result = await promise;
      expect(result.data).toEqual({ rows: "x".repeat(120), n: 12 });

      // ...and every chunk was individually acknowledged in order.
      const acks = ws.sentFrames
        .slice(1) // frame 0 is the original Query
        .map((f) => decodeMessage(f))
        .filter((m) => m.type === BifrostMessageType.ChunkAck);
      expect(acks).toHaveLength(frames.length);
      expect(acks.every((a) => a.requestId === sentId)).toBe(true);
      expect(acks.map((a) => a.chunkInfo.sequence)).toEqual(
        frames.map((_, i) => i)
      );
    });

    it("clears in-progress reassemblers on close()", async () => {
      const ws = tracker.last;
      const promise = chunkedClient.query("{ big }");
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

      const inner = emptyMessage({
        requestId: sentId,
        type: BifrostMessageType.Result,
        payload: jsonPayload({ partial: true }),
      });
      const frames = buildChunkFrames(sentId, inner, 6);
      // Deliver only the first frame, then close mid-flight.
      ws.receive(frames[0]!);

      const assertion = expect(promise).rejects.toThrowError(/Connection closed/);
      chunkedClient.close();
      await assertion;
      expect(chunkedClient.pendingCount).toBe(0);
    });
  });
});

describe("FakeWebSocket constructor static OPEN", () => {
  it("exposes OPEN matching the IWebSocketConstructor contract", () => {
    const tracker = createFakeWebSocketConstructor();
    expect(tracker.ctor.OPEN).toBe(FakeWebSocketReadyState.OPEN);
    const ws = new tracker.ctor("ws://example.invalid");
    expect(ws).toBeInstanceOf(FakeWebSocket);
    expect(tracker.instances).toContain(ws);
    expect(tracker.last).toBe(ws);
  });
});
