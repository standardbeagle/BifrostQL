// A small RESP2 client for takes: no dependencies, TLS with a pinned CA,
// pipelining. send(cmds) writes every command at once and resolves with the
// replies in order, so a take can time a pipelined burst end to end.
//
//   const c = await respConnect({host, port, ca, servername});
//   await c.send([['AUTH', user, pass]]);
//   const [row] = await c.send([['GET', 'product:42']]);
//   c.close();
//
// A reply is a string (simple or bulk), a number, null (nil), an array, or
// {error: 'ERR ...'} for an error reply (never thrown: a refusal is a reply).
import tls from 'node:tls';

export async function respConnect({host = '127.0.0.1', port, ca, servername = 'localhost'}) {
  const sock = await new Promise((resolve, reject) => {
    const s = tls.connect({host, port, ca, servername}, () => resolve(s));
    s.once('error', reject);
  });
  let buf = Buffer.alloc(0);
  const waiting = []; // {left, out, resolve, reject}
  const parse = (b, i) => {
    // Returns [value, nextIndex] or null when b holds no whole reply at i.
    if (i >= b.length) return null;
    const eol = b.indexOf('\r\n', i);
    if (eol < 0) return null;
    const type = String.fromCharCode(b[i]);
    const line = b.toString('utf8', i + 1, eol);
    const next = eol + 2;
    switch (type) {
      case '+': return [line, next];
      case '-': return [{error: line}, next];
      case ':': return [Number(line), next];
      case '_': return [null, next];
      case '$': {
        const n = Number(line);
        if (n < 0) return [null, next];
        if (b.length < next + n + 2) return null;
        return [b.toString('utf8', next, next + n), next + n + 2];
      }
      case '*': case '%': {
        const n = Number(line) * (type === '%' ? 2 : 1);
        if (n < 0) return [null, next];
        const out = []; let j = next;
        for (let k = 0; k < n; k++) { const r = parse(b, j); if (!r) return null; out.push(r[0]); j = r[1]; }
        return [out, j];
      }
      default: throw new Error(`resp: unexpected reply type ${JSON.stringify(type)}`);
    }
  };
  sock.on('data', (chunk) => {
    buf = buf.length ? Buffer.concat([buf, chunk]) : chunk;
    let i = 0;
    while (waiting.length) {
      const r = parse(buf, i);
      if (!r) break;
      i = r[1];
      const w = waiting[0];
      w.out.push(r[0]);
      if (--w.left === 0) { waiting.shift(); w.resolve(w.out); }
    }
    buf = buf.subarray(i);
  });
  const fail = (e) => { while (waiting.length) waiting.shift().reject(e); };
  sock.on('error', fail);
  sock.on('close', () => fail(new Error('resp: connection closed')));
  const encode = (cmd) => {
    const parts = cmd.map((a) => Buffer.from(String(a), 'utf8'));
    return Buffer.concat([Buffer.from(`*${parts.length}\r\n`), ...parts.flatMap((p) => [Buffer.from(`$${p.length}\r\n`), p, Buffer.from('\r\n')])]);
  };
  return {
    send(cmds) {
      if (!cmds.length) return Promise.resolve([]);
      return new Promise((resolve, reject) => {
        waiting.push({left: cmds.length, out: [], resolve, reject});
        sock.write(Buffer.concat(cmds.map(encode)));
      });
    },
    close() { sock.end(); },
  };
}
