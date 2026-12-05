import { BinaryWriter, WireType } from "@bufbuild/protobuf/wire";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  BifrostBinaryClient,
  BifrostMessageType,
  decodeMessage,
  emptyChunkInfo,
  encodeMessage,
  type BifrostMessage,
} from "./index.js";
import { crc32 } from "./chunking.js";
import {
  MAX_QUEUE_SIZE,
  StreamingQueue,
  ingestStreamingChunk,
  type StreamChunk,
} from "./streaming.js";
import {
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
 * Mirrors the helper used in index.test.ts: serializes an inner Result
 * BifrostMessage and slices its bytes into N Chunk frames.
 */
function buildChunkFrames(
  requestId: number,
  inner: BifrostMessage,
  chunkSize: number
): Uint8Array[] {
  return sliceIntoChunkFrames(requestId, encodeMessage(inner), chunkSize);
}

function concatBytes(parts: Uint8Array[]): Uint8Array {
  const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
  let offset = 0;
  for (const p of parts) {
    out.set(p, offset);
    offset += p.length;
  }
  return out;
}

/** Slices a serialized message into Chunk frames, as ChunkSender.SplitIntoChunks does. */
function sliceIntoChunkFrames(
  requestId: number,
  serialized: Uint8Array,
  chunkSize: number
): Uint8Array[] {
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

describe("StreamingQueue", () => {
  it("yields pushed chunks in sequence order via for-await", async () => {
    const queue = new StreamingQueue(1, () => {});
    const c0: StreamChunk = {
      requestId: 1,
      sequence: 0,
      totalChunks: 2,
      bytes: new Uint8Array([1]),
      isLast: false,
    };
    const c1: StreamChunk = {
      requestId: 1,
      sequence: 1,
      totalChunks: 2,
      bytes: new Uint8Array([2]),
      isLast: true,
    };
    queue.push(c0);
    queue.push(c1);
    queue.complete();

    const collected: StreamChunk[] = [];
    for await (const chunk of queue) {
      collected.push(chunk);
    }
    expect(collected.map((c) => c.sequence)).toEqual([0, 1]);
  });

  it("buffers out-of-order pushes and emits in sequence order", async () => {
    const queue = new StreamingQueue(1, () => {});
    const make = (seq: number, isLast: boolean): StreamChunk => ({
      requestId: 1,
      sequence: seq,
      totalChunks: 4,
      bytes: new Uint8Array([seq]),
      isLast,
    });

    queue.push(make(2, false));
    queue.push(make(0, false));
    queue.push(make(3, true));
    queue.push(make(1, false));
    queue.complete();

    const collected: number[] = [];
    for await (const chunk of queue) {
      collected.push(chunk.sequence);
    }
    expect(collected).toEqual([0, 1, 2, 3]);
  });

  it("rejects in-progress next() when error() is called", async () => {
    const queue = new StreamingQueue(1, () => {});
    const pending = queue.next();
    queue.error(new Error("boom"));
    await expect(pending).rejects.toThrowError("boom");
  });

  it("calls cleanup exactly once when return() is invoked via break", async () => {
    let cleanups = 0;
    const queue = new StreamingQueue(1, () => {
      cleanups++;
    });
    queue.push({
      requestId: 1,
      sequence: 0,
      totalChunks: 3,
      bytes: new Uint8Array([0]),
      isLast: false,
    });
    queue.push({
      requestId: 1,
      sequence: 1,
      totalChunks: 3,
      bytes: new Uint8Array([1]),
      isLast: false,
    });

    for await (const _ of queue) {
      break;
    }
    expect(cleanups).toBe(1);

    // A second return() (e.g. from generator finalization) must not double-cleanup.
    await queue.return();
    expect(cleanups).toBe(1);
  });

  it("errors with backpressure message when queue exceeds MAX_QUEUE_SIZE", async () => {
    const queue = new StreamingQueue(1, () => {});
    // Push MAX_QUEUE_SIZE + 1 contiguous chunks without consuming so the
    // ready buffer overflows. The (MAX_QUEUE_SIZE+1)-th push triggers error().
    for (let i = 0; i <= MAX_QUEUE_SIZE; i++) {
      queue.push({
        requestId: 1,
        sequence: i,
        totalChunks: MAX_QUEUE_SIZE + 2,
        bytes: new Uint8Array([i & 0xff]),
        isLast: false,
      });
    }

    // Drain the buffered chunks (they were accepted before the overflow), then
    // expect the next call to surface the backpressure error.
    let drained = 0;
    while (drained < MAX_QUEUE_SIZE) {
      const result = await queue.next();
      if (result.done) break;
      drained++;
    }
    expect(drained).toBe(MAX_QUEUE_SIZE);
    await expect(queue.next()).rejects.toThrowError(/exceeded MAX_QUEUE_SIZE/);
  });

  it("drops an already-consumed sequence so a stale retransmit can't wedge auto-complete", async () => {
    let cleanups = 0;
    const queue = new StreamingQueue(1, () => {
      cleanups++;
    });
    const make = (seq: number): StreamChunk => ({
      requestId: 1,
      sequence: seq,
      totalChunks: 2,
      bytes: new Uint8Array([seq]),
      isLast: seq === 1,
    });

    // Deliver seq 0, then a duplicate/stale seq 0 (as after a resume), then the
    // final seq 1. Before the fix, the stale seq-0 parked in pendingChunks and
    // blocked the `pendingChunks.size === 0` auto-complete check forever.
    queue.push(make(0));
    queue.push(make(0)); // stale — already consumed
    queue.push(make(1));

    // The stale chunk was dropped, not buffered.
    expect(queue.bufferedCount).toBe(2); // seq 0 and seq 1 sit in `ready`
    // The final chunk auto-completed the queue → cleanup ran exactly once.
    expect(cleanups).toBe(1);

    const collected: number[] = [];
    for await (const chunk of queue) {
      collected.push(chunk.sequence);
    }
    expect(collected).toEqual([0, 1]);
  });

  it("push() is a no-op once the queue is closed or errored", () => {
    const queue = new StreamingQueue(1, () => {});
    queue.error(new Error("done"));
    queue.push({
      requestId: 1,
      sequence: 0,
      totalChunks: 1,
      bytes: new Uint8Array([1]),
      isLast: true,
    });
    // bufferedCount should still be zero (push was rejected).
    expect(queue.bufferedCount).toBe(0);
  });

  it("error() is idempotent — second call is ignored", async () => {
    const queue = new StreamingQueue(1, () => {});
    queue.error(new Error("first"));
    queue.error(new Error("second"));
    await expect(queue.next()).rejects.toThrowError("first");
  });

  it("wakeConsumer delivers a chunk to a waiting next()", async () => {
    const queue = new StreamingQueue(1, () => {});
    // Consumer awaits before any chunk is pushed.
    const pending = queue.next();
    queue.push({
      requestId: 1,
      sequence: 0,
      totalChunks: 1,
      bytes: new Uint8Array([7]),
      isLast: true,
    });
    const result = await pending;
    expect(result.done).toBe(false);
    if (!result.done) {
      expect(result.value.bytes).toEqual(new Uint8Array([7]));
    }
  });

  it("wakeConsumer signals done to a waiting next() when complete() is called with no chunks", async () => {
    const queue = new StreamingQueue(1, () => {});
    const pending = queue.next();
    queue.complete();
    const result = await pending;
    expect(result.done).toBe(true);
  });

  it("return() resolves a waiting next() with done:true", async () => {
    const queue = new StreamingQueue(1, () => {});
    const pending = queue.next();
    await queue.return();
    const result = await pending;
    expect(result.done).toBe(true);
  });

  it("throw() rejects with the error and runs cleanup", async () => {
    let cleanups = 0;
    const queue = new StreamingQueue(1, () => {
      cleanups++;
    });
    await expect(queue.throw(new Error("user-thrown"))).rejects.toThrowError(
      "user-thrown"
    );
    expect(cleanups).toBe(1);
  });

  it("throw() wraps non-Error values into an Error", async () => {
    const queue = new StreamingQueue(1, () => {});
    await expect(queue.throw("string-thrown")).rejects.toThrowError(
      "string-thrown"
    );
  });
});

describe("ingestStreamingChunk", () => {
  function chunkMessage(
    overrides: Partial<BifrostMessage> = {}
  ): BifrostMessage {
    return {
      requestId: 1,
      type: BifrostMessageType.Chunk,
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

  it("errors the queue when total <= 0", async () => {
    const queue = new StreamingQueue(1, () => {});
    const ok = ingestStreamingChunk(
      queue,
      chunkMessage({
        chunkInfo: { sequence: 0, total: 0, offset: 0, totalBytes: 0, checksum: 0 },
      })
    );
    expect(ok).toBe(false);
    await expect(queue.next()).rejects.toThrowError(/total=0/);
  });

  it("errors the queue when sequence is out of range", async () => {
    const queue = new StreamingQueue(1, () => {});
    const ok = ingestStreamingChunk(
      queue,
      chunkMessage({
        chunkInfo: { sequence: 5, total: 3, offset: 0, totalBytes: 0, checksum: 0 },
      })
    );
    expect(ok).toBe(false);
    await expect(queue.next()).rejects.toThrowError(/out of range/);
  });

  it("returns true when the chunk validates and is accepted", async () => {
    const queue = new StreamingQueue(1, () => {});
    const payload = new Uint8Array([10, 20, 30]);
    // A one-chunk transfer: the fragment is the whole serialized message.
    const fragment = encodeMessage(
      emptyMessage({ requestId: 1, type: BifrostMessageType.Result, payload })
    );
    const ok = ingestStreamingChunk(
      queue,
      chunkMessage({
        payload: fragment,
        chunkInfo: {
          sequence: 0,
          total: 1,
          offset: 0,
          totalBytes: fragment.length,
          checksum: crc32(fragment),
        },
      })
    );
    expect(ok).toBe(true);
    // Drain the single chunk; the queue auto-completes after the final chunk.
    const first = await queue.next();
    expect(first.done).toBe(false);
    if (!first.done) {
      expect(first.value.bytes).toEqual(payload);
      expect(first.value.isLast).toBe(true);
    }
    const done = await queue.next();
    expect(done.done).toBe(true);
  });
});

describe("BifrostBinaryClient.stream()", () => {
  let tracker: FakeWebSocketTracker;
  let client: BifrostBinaryClient;

  beforeEach(async () => {
    tracker = createFakeWebSocketConstructor();
    client = new BifrostBinaryClient({
      url: TEST_URL,
      WebSocket: tracker.ctor,
      requestTimeoutMs: 5_000,
    });
    const p = client.connect();
    tracker.last.simulateOpen();
    await p;
  });

  afterEach(() => {
    if (client.connected) client.close();
  });

  it("stream() yields each verified chunk in sequence order even when wire-shuffled", async () => {
    const ws = tracker.last;
    const inner = emptyMessage({
      requestId: 1, // requestId is rewritten by the helper-based frame builder; clientside id=1
      type: BifrostMessageType.Result,
      payload: new TextEncoder().encode(
        JSON.stringify({ rows: ["a", "b", "c", "d"], n: 4 })
      ),
    });

    const iterator = client.stream("{ big }");
    // The send happened synchronously inside stream() during createChunkStream.
    const sent = decodeMessage(ws.sentFrames[0]!);
    expect(sent.type).toBe(BifrostMessageType.Query);
    expect(sent.query).toBe("{ big }");
    const sentId = sent.requestId;

    const frames = buildChunkFrames(sentId, inner, 8);
    expect(frames.length).toBeGreaterThanOrEqual(4);

    // Deliver in reverse order — the queue must still emit 0,1,2,...
    for (let i = frames.length - 1; i >= 0; i--) {
      ws.receive(frames[i]!);
    }

    const collected: StreamChunk[] = [];
    for await (const chunk of iterator) {
      collected.push(chunk);
    }

    expect(collected.length).toBe(frames.length);
    expect(collected.map((c) => c.sequence)).toEqual(
      frames.map((_, i) => i)
    );
    // isLast is only true on the final chunk
    expect(collected.filter((c) => c.isLast).length).toBe(1);
    expect(collected[collected.length - 1]!.isLast).toBe(true);
    expect(collected[0]!.totalChunks).toBe(frames.length);
  });

  it("for-await loop terminates cleanly after the last chunk", async () => {
    const ws = tracker.last;
    const inner = emptyMessage({
      requestId: 1,
      type: BifrostMessageType.Result,
      payload: new TextEncoder().encode("hello world chunked stream payload"),
    });

    const iterator = client.stream("{ big }");
    const sentId = decodeMessage(ws.sentFrames[0]!).requestId;
    for (const frame of buildChunkFrames(sentId, inner, 6)) {
      ws.receive(frame);
    }

    let loopRan = false;
    for await (const _ of iterator) {
      loopRan = true;
    }
    expect(loopRan).toBe(true);
    expect(client.pendingCount).toBe(0);
  });

  it("single-chunk (non-chunked Result) yields exactly one StreamChunk", async () => {
    const ws = tracker.last;
    const iterator = client.stream("{ small }");
    const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

    const payload = new TextEncoder().encode(
      JSON.stringify({ small: "yes" })
    );
    ws.receive(
      encodeMessage(
        emptyMessage({
          requestId: sentId,
          type: BifrostMessageType.Result,
          payload,
        })
      )
    );

    const collected: StreamChunk[] = [];
    for await (const chunk of iterator) {
      collected.push(chunk);
    }
    expect(collected).toHaveLength(1);
    expect(collected[0]!.sequence).toBe(0);
    expect(collected[0]!.totalChunks).toBe(1);
    expect(collected[0]!.isLast).toBe(true);
    expect(collected[0]!.bytes).toEqual(payload);
  });

  it("yields only payload bytes for a chunked response, the same bytes as the non-chunked path", async () => {
    const ws = tracker.last;
    const payload = new TextEncoder().encode(
      JSON.stringify({ data: { rows: "x".repeat(300) } })
    );

    const small = client.stream("{ small }");
    const smallId = decodeMessage(ws.sentFrames[0]!).requestId;
    ws.receive(
      encodeMessage(
        emptyMessage({ requestId: smallId, type: BifrostMessageType.Result, payload })
      )
    );
    const unchunked: Uint8Array[] = [];
    for await (const chunk of small) unchunked.push(chunk.bytes);

    const big = client.stream("{ big }");
    const bigId = decodeMessage(ws.sentFrames.at(-1)!).requestId;
    // Chunk size 3 puts fragment boundaries inside the envelope's tag and
    // length varints, as the server's slicing can.
    const frames = buildChunkFrames(
      bigId,
      emptyMessage({ requestId: bigId, type: BifrostMessageType.Result, payload }),
      3
    );
    for (const frame of frames) ws.receive(frame);
    const chunked: StreamChunk[] = [];
    for await (const chunk of big) chunked.push(chunk);

    expect(chunked).toHaveLength(frames.length);
    expect(concatBytes(chunked.map((c) => c.bytes))).toEqual(payload);
    expect(concatBytes(unchunked)).toEqual(payload);
  });

  it("fails a chunked stream whose envelope carries errors, before yielding payload", async () => {
    const ws = tracker.last;
    const iterator = client.stream("{ big }");
    const sentId = decodeMessage(ws.sentFrames[0]!).requestId;
    // The server writes the errors ahead of the payload (BifrostMessage.WriteEnvelope).
    const inner = new BinaryWriter()
      .tag(1, WireType.Varint)
      .uint32(sentId)
      .tag(2, WireType.Varint)
      .int32(BifrostMessageType.Result)
      .tag(6, WireType.LengthDelimited)
      .string("column secret denied")
      .tag(5, WireType.LengthDelimited)
      .bytes(new TextEncoder().encode(JSON.stringify({ data: { a: "y".repeat(60) } })))
      .finish();
    for (const frame of sliceIntoChunkFrames(sentId, inner, 16)) ws.receive(frame);

    const seen: StreamChunk[] = [];
    let caught: Error | null = null;
    try {
      for await (const chunk of iterator) seen.push(chunk);
    } catch (err) {
      caught = err as Error;
    }
    expect(caught?.message).toBe("column secret denied");
    expect(concatBytes(seen.map((c) => c.bytes))).toHaveLength(0);
  });

  it("server Error frame mid-stream causes the iterator to throw", async () => {
    const ws = tracker.last;
    const inner = emptyMessage({
      requestId: 1,
      type: BifrostMessageType.Result,
      payload: new TextEncoder().encode("partial payload before error"),
    });
    const iterator = client.stream("{ broken }");
    const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

    const frames = buildChunkFrames(sentId, inner, 6);
    // Deliver the first chunk, then a server Error frame (non-chunked).
    ws.receive(frames[0]!);
    ws.receive(
      encodeMessage(
        emptyMessage({
          requestId: sentId,
          type: BifrostMessageType.Error,
          errors: ["query failed mid-stream"],
        })
      )
    );

    const seen: StreamChunk[] = [];
    let caught: Error | null = null;
    try {
      for await (const chunk of iterator) {
        seen.push(chunk);
      }
    } catch (err) {
      caught = err as Error;
    }
    expect(seen).toHaveLength(1);
    expect(caught).toBeInstanceOf(Error);
    expect(caught!.message).toMatch(/query failed mid-stream/);
  });

  it("closing the client mid-stream terminates the iterator with a connection-closed error", async () => {
    const ws = tracker.last;
    const iterator = client.stream("{ big }");
    const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

    const inner = emptyMessage({
      requestId: sentId,
      type: BifrostMessageType.Result,
      payload: new TextEncoder().encode("partial bytes"),
    });
    const frames = buildChunkFrames(sentId, inner, 6);
    ws.receive(frames[0]!);

    // Start consuming, then close.
    const consumer = (async () => {
      const seen: StreamChunk[] = [];
      for await (const chunk of iterator) {
        seen.push(chunk);
      }
      return seen;
    })();

    client.close();
    await expect(consumer).rejects.toThrowError(/Connection closed/);
  });

  it("`break` in the consumer cleans up the streaming registration", async () => {
    const ws = tracker.last;
    const inner = emptyMessage({
      requestId: 1,
      type: BifrostMessageType.Result,
      payload: new TextEncoder().encode(
        "longer payload split into many chunks for testing break"
      ),
    });
    const iterator = client.stream("{ big }");
    const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

    const frames = buildChunkFrames(sentId, inner, 6);
    expect(frames.length).toBeGreaterThanOrEqual(3);

    // Deliver the first two chunks so the consumer has something to process.
    ws.receive(frames[0]!);
    ws.receive(frames[1]!);

    let i = 0;
    for await (const _ of iterator) {
      if (++i === 1) break;
    }

    // After break, the streaming queue must have been removed from the client
    // so further chunks for the same id are treated as unknown.
    // Use the documented public surface: pendingCount is unaffected by
    // streaming, but a fresh stream should reuse a new requestId cleanly.
    // (The received chunks were each ChunkAck'd, so the follow-up Query is
    // the most recent outbound frame, not index 1.)
    const followup = client.stream("{ next }");
    const followupId = decodeMessage(
      ws.sentFrames[ws.sentFrames.length - 1]!
    ).requestId;
    expect(followupId).not.toBe(sentId);
    // Cancel the follow-up too.
    await followup.return!();
  });

  it("rejects checksum-mismatched chunks and terminates the iterator", async () => {
    const ws = tracker.last;
    const inner = emptyMessage({
      requestId: 1,
      type: BifrostMessageType.Result,
      payload: new TextEncoder().encode("payload to corrupt"),
    });
    const iterator = client.stream("{ big }");
    const sentId = decodeMessage(ws.sentFrames[0]!).requestId;

    const frames = buildChunkFrames(sentId, inner, 6);
    // Corrupt the second frame's checksum.
    const decoded = decodeMessage(frames[1]!);
    decoded.chunkInfo.checksum = (decoded.chunkInfo.checksum ^ 0xffffffff) >>> 0;
    const corrupted = encodeMessage(decoded);

    ws.receive(frames[0]!);
    ws.receive(corrupted);

    let caught: Error | null = null;
    try {
      for await (const _ of iterator) {
        // intentionally consume chunks until the error surfaces
      }
    } catch (err) {
      caught = err as Error;
    }
    expect(caught).toBeInstanceOf(Error);
    expect(caught!.message).toMatch(/CRC32 mismatch/);
  });

  it("acknowledges each streamed chunk with a ChunkAck frame", async () => {
    const ws = tracker.last;
    const inner = emptyMessage({
      requestId: 1,
      type: BifrostMessageType.Result,
      payload: new TextEncoder().encode(
        JSON.stringify({ rows: "y".repeat(100) })
      ),
    });

    const iterator = client.stream("{ big }");
    const sentId = decodeMessage(ws.sentFrames[0]!).requestId;
    const frames = buildChunkFrames(sentId, inner, 8);
    // More chunks than the server's default ack window (8), so a client that
    // never acks would deadlock the server's ChunkSender mid-response.
    expect(frames.length).toBeGreaterThan(8);

    for (const frame of frames) {
      ws.receive(frame);
    }

    const collected: StreamChunk[] = [];
    for await (const chunk of iterator) {
      collected.push(chunk);
    }
    expect(collected).toHaveLength(frames.length);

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

  function ackedSequences(ws: FakeWebSocketTracker["last"]): number[] {
    return ws.sentFrames
      .map((f) => decodeMessage(f))
      .filter((m) => m.type === BifrostMessageType.ChunkAck)
      .map((m) => m.chunkInfo.sequence);
  }

  it("acks a streamed chunk only when the consumer takes it, so the server's window paces the transfer", async () => {
    const ws = tracker.last;
    const iterator = client.stream("{ big }");
    const sentId = decodeMessage(ws.sentFrames[0]!).requestId;
    const inner = emptyMessage({
      requestId: sentId,
      type: BifrostMessageType.Result,
      payload: new TextEncoder().encode(JSON.stringify({ data: "z".repeat(60) })),
    });
    const frames = buildChunkFrames(sentId, inner, 8);
    expect(frames.length).toBeGreaterThan(8);

    // The server's window: it sends 8 and waits for an ack.
    for (const frame of frames.slice(0, 8)) ws.receive(frame);
    expect(ackedSequences(ws)).toEqual([]);

    const first = await iterator.next();
    expect(first.done).toBe(false);
    expect(ackedSequences(ws)).toEqual([0]);

    await iterator.next();
    expect(ackedSequences(ws)).toEqual([0, 1]);

    for (const frame of frames.slice(8)) ws.receive(frame);
    for await (const _ of iterator) {
      // drain
    }
    expect(ackedSequences(ws)).toEqual(frames.map((_, i) => i));
  });

  it("acks every held chunk when the consumer breaks, then ack-drops the rest", async () => {
    const ws = tracker.last;
    const iterator = client.stream("{ big }");
    const sentId = decodeMessage(ws.sentFrames[0]!).requestId;
    const inner = emptyMessage({
      requestId: sentId,
      type: BifrostMessageType.Result,
      payload: new TextEncoder().encode(JSON.stringify({ data: "w".repeat(60) })),
    });
    const frames = buildChunkFrames(sentId, inner, 8);

    // Chunk 4 arrives ahead of 3: one held out of order, the rest in order.
    for (const i of [0, 1, 2, 4]) ws.receive(frames[i]!);
    await iterator.next();
    expect(ackedSequences(ws)).toEqual([0]);

    await iterator.return!();
    expect(ackedSequences(ws).sort((a, b) => a - b)).toEqual([0, 1, 2, 4]);

    for (const frame of frames.slice(3)) {
      if (frame !== frames[4]) ws.receive(frame);
    }
    const acked = ackedSequences(ws);
    expect(acked).toHaveLength(frames.length);
    expect(new Set(acked).size).toBe(frames.length);
  });

  it("streamMutation() sends a Mutation-typed frame", async () => {
    const ws = tracker.last;
    const iterator = client.streamMutation(
      "mutation { upload(input: $i) { id } }",
      { i: 1 }
    );
    const sent = decodeMessage(ws.sentFrames[0]!);
    expect(sent.type).toBe(BifrostMessageType.Mutation);
    expect(sent.variablesJson).toBe(JSON.stringify({ i: 1 }));

    // Resolve the stream so the test cleans up.
    ws.receive(
      encodeMessage(
        emptyMessage({
          requestId: sent.requestId,
          type: BifrostMessageType.Result,
          payload: new Uint8Array([42]),
        })
      )
    );
    const collected: StreamChunk[] = [];
    for await (const chunk of iterator) {
      collected.push(chunk);
    }
    expect(collected).toHaveLength(1);
    expect(collected[0]!.bytes).toEqual(new Uint8Array([42]));
  });

  it("stream() returns an iterator that immediately errors when not connected", async () => {
    const offline = new BifrostBinaryClient({
      url: TEST_URL,
      WebSocket: tracker.ctor,
    });
    const iterator = offline.stream("{ x }");
    await expect(iterator.next()).rejects.toThrowError("Not connected");
  });

  it("tombstones a stream torn down early so the server's later chunks are ack-dropped, not error-sprayed", async () => {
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

    const inner = emptyMessage({
      requestId: 1,
      type: BifrostMessageType.Result,
      payload: new TextEncoder().encode(
        "a long streaming payload split across several chunks for the break test"
      ),
    });
    const iterator = c.stream("{ big }");
    const sentId = decodeMessage(ws.sentFrames[0]!).requestId;
    const frames = buildChunkFrames(sentId, inner, 6);
    expect(frames.length).toBeGreaterThanOrEqual(4);

    // Deliver the first two chunks, consume one, then break out of the loop.
    ws.receive(frames[0]!);
    ws.receive(frames[1]!);
    let i = 0;
    for await (const _ of iterator) {
      if (++i === 1) break;
    }

    // The server has no cancel frame and keeps streaming the rest on the shared
    // socket. Before the fix removeStreamingQueue cleared bookkeeping without a
    // tombstone, so every remaining chunk hit the unknown-requestId branch —
    // spraying onError and never acking, stalling the server's ack window.
    for (let k = 2; k < frames.length; k++) {
      ws.receive(frames[k]!);
    }
    expect(onError).not.toHaveBeenCalled();

    // Every chunk was acked so the server's send window keeps moving.
    const acks = ws.sentFrames
      .map((f) => decodeMessage(f))
      .filter(
        (m) => m.type === BifrostMessageType.ChunkAck && m.requestId === sentId
      );
    expect(acks.map((a) => a.chunkInfo.sequence)).toEqual(
      frames.map((_, idx) => idx)
    );

    c.close();
  });

  it("does not tombstone a stream that completed normally (no ack-drop needed)", async () => {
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

    const inner = emptyMessage({
      requestId: 1,
      type: BifrostMessageType.Result,
      payload: new TextEncoder().encode("fully consumed streaming payload here"),
    });
    const iterator = c.stream("{ big }");
    const sentId = decodeMessage(ws.sentFrames[0]!).requestId;
    const frames = buildChunkFrames(sentId, inner, 6);

    for (const frame of frames) ws.receive(frame);
    const collected: StreamChunk[] = [];
    for await (const chunk of iterator) collected.push(chunk);
    expect(collected).toHaveLength(frames.length);

    // The stream received every chunk, so no tombstone was set. A genuinely
    // stray chunk for the now-finished id is an anomaly again → onError.
    ws.receive(frames[0]!);
    expect(onError).toHaveBeenCalledOnce();
    expect((onError.mock.calls[0]![0] as Error).message).toMatch(
      /unknown requestId/
    );

    c.close();
  });

  it("times out a stream whose server never sends a chunk", async () => {
    vi.useFakeTimers();
    try {
      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        requestTimeoutMs: 3_000,
      });
      const cp = c.connect();
      tracker.last.simulateOpen();
      await cp;

      const iterator = c.stream("{ silent }");
      const consume = (async () => {
        for await (const _ of iterator) {
          // never reached — the server stays silent
        }
      })();
      const assertion = expect(consume).rejects.toThrowError(
        /Streaming request \d+ timed out/
      );
      await vi.advanceTimersByTimeAsync(3_000);
      await assertion;
      c.close();
    } finally {
      vi.useRealTimers();
    }
  });

  it("never times out a stream while its consumer holds chunks, however slow it is", async () => {
    // The server's window is full and it waits for acks the client sends only
    // when the consumer takes a chunk. The silence is the consumer's, not the
    // server's, so the idle timer must not fail the stream.
    vi.useFakeTimers();
    try {
      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        requestTimeoutMs: 1_000,
      });
      const cp = c.connect();
      tracker.last.simulateOpen();
      await cp;
      const ws = tracker.last;

      const iterator = c.stream("{ big }");
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;
      const inner = emptyMessage({
        requestId: sentId,
        type: BifrostMessageType.Result,
        payload: new TextEncoder().encode(JSON.stringify({ data: "s".repeat(60) })),
      });
      const frames = buildChunkFrames(sentId, inner, 8);
      expect(frames.length).toBeGreaterThan(4);

      // The server's window of 2, then nothing until an ack arrives.
      let delivered = 0;
      const deliverWindow = () => {
        const acked = ackedSequences(ws).length;
        while (delivered < frames.length && delivered < acked + 2) {
          ws.receive(frames[delivered++]!);
        }
      };
      deliverWindow();

      const collected: StreamChunk[] = [];
      for (;;) {
        // The consumer spends 60x requestTimeoutMs on every chunk.
        await vi.advanceTimersByTimeAsync(60_000);
        const next = await iterator.next();
        if (next.done) break;
        collected.push(next.value);
        deliverWindow();
      }
      expect(collected).toHaveLength(frames.length);
      c.close();
    } finally {
      vi.useRealTimers();
    }
  });

  it("still times out a stream whose server goes silent while the consumer waits", async () => {
    // Control for the test above: with nothing held for the consumer, silence
    // is the server's and the idle timer fires.
    vi.useFakeTimers();
    try {
      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        requestTimeoutMs: 1_000,
      });
      const cp = c.connect();
      tracker.last.simulateOpen();
      await cp;
      const ws = tracker.last;

      const iterator = c.stream("{ big }");
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;
      const inner = emptyMessage({
        requestId: sentId,
        type: BifrostMessageType.Result,
        payload: new TextEncoder().encode(JSON.stringify({ data: "t".repeat(60) })),
      });
      const frames = buildChunkFrames(sentId, inner, 8);
      ws.receive(frames[0]!);
      expect((await iterator.next()).done).toBe(false);

      const waiting = iterator.next();
      const assertion = expect(waiting).rejects.toThrowError(/timed out/);
      await vi.advanceTimersByTimeAsync(1_000);
      await assertion;
      c.close();
    } finally {
      vi.useRealTimers();
    }
  });

  it("resets the streaming idle timeout on each chunk so a steady stream never trips it", async () => {
    vi.useFakeTimers();
    try {
      const c = new BifrostBinaryClient({
        url: TEST_URL,
        WebSocket: tracker.ctor,
        requestTimeoutMs: 1_000,
      });
      const cp = c.connect();
      tracker.last.simulateOpen();
      await cp;
      const ws = tracker.last;

      const iterator = c.stream("{ big }");
      const sentId = decodeMessage(ws.sentFrames[0]!).requestId;
      const inner = emptyMessage({
        requestId: sentId,
        type: BifrostMessageType.Result,
        payload: new TextEncoder().encode(
          "payload delivered in a steady drip across many chunks over time"
        ),
      });
      const frames = buildChunkFrames(sentId, inner, 6);
      expect(frames.length).toBeGreaterThanOrEqual(4);

      const collected: StreamChunk[] = [];
      const consume = (async () => {
        for await (const chunk of iterator) collected.push(chunk);
      })();

      // Deliver a chunk every 800ms — under the 1000ms idle window each time, so
      // the total elapsed time far exceeds requestTimeoutMs without a timeout.
      for (const frame of frames) {
        ws.receive(frame);
        await vi.advanceTimersByTimeAsync(800);
      }

      await consume;
      expect(collected).toHaveLength(frames.length);
      c.close();
    } finally {
      vi.useRealTimers();
    }
  });
});
