/** The no-crypto path's last monotonic value: each id takes a larger one. */
let lastMonotonic = 0;

function formatV4(bytes: Uint8Array): string {
  // RFC 4122 v4: version nibble 4, variant bits 10xx.
  bytes[6] = (bytes[6] & 0x0f) | 0x40;
  bytes[8] = (bytes[8] & 0x3f) | 0x80;
  const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, '0'));
  return (
    hex.slice(0, 4).join('') +
    '-' +
    hex.slice(4, 6).join('') +
    '-' +
    hex.slice(6, 8).join('') +
    '-' +
    hex.slice(8, 10).join('') +
    '-' +
    hex.slice(10, 16).join('')
  );
}

/**
 * A random RFC 4122 version 4 UUID, on every runtime react runs on.
 *
 * Tries, in order, each looked up through `globalThis.crypto` at call time:
 *
 * 1. `crypto.randomUUID()`: secure contexts and Node 19+.
 * 2. `crypto.getRandomValues()`: 16 random bytes formatted as a v4 UUID. It
 *    also works on a non-secure origin (a LAN IP over plain HTTP, such as
 *    `bifrostui --expose`), where `randomUUID` is missing.
 * 3. No crypto at all (old Node SSR, unusual embedders): a v4-shaped id from
 *    `Math.random`, with 48 bits from a monotonic source (`Date.now()` plus a
 *    module counter), so two ids from one process never repeat.
 *
 * Path 3 guarantees uniqueness only, not unpredictability. That is acceptable
 * for its one use, the `Idempotency-Key` of a write: the server keys a
 * recorded operation id by its owner (`OwnerOf` in
 * `src/BifrostQL.Core/Modules/OperationId/OperationIdExecution.cs`) and
 * refuses an id from a caller with no user id, so a guessed key cannot reach
 * another user's record.
 */
export function randomUuid(): string {
  const crypto = globalThis.crypto as Crypto | undefined;
  if (typeof crypto?.randomUUID === 'function') {
    return crypto.randomUUID();
  }
  const bytes = new Uint8Array(16);
  if (typeof crypto?.getRandomValues === 'function') {
    crypto.getRandomValues(bytes);
    return formatV4(bytes);
  }
  // 48 monotonic bits: the clock in milliseconds, or one more than the last
  // id's value when that is larger (several ids in one millisecond, or a clock
  // set back). It only grows, so no two ids in one process share it. 48 bits
  // of milliseconds last about 8900 years.
  const monotonic = Math.max(lastMonotonic + 1, Date.now());
  lastMonotonic = monotonic;
  for (let i = 0; i < 6; i++) {
    bytes[i] = Math.floor(monotonic / 2 ** (8 * (5 - i))) % 256;
  }
  for (let i = 6; i < 16; i++) {
    bytes[i] = Math.floor(Math.random() * 256);
  }
  return formatV4(bytes);
}
