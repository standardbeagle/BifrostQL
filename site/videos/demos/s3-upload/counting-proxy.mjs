// A TCP proxy on 127.0.0.1 that counts the bytes passing through it, headers
// included, for whoever opened the connection: a browser, or the server.
//
//   counts()        {browser, server}, each {toServer, toClient}, since reset()
//   hold()          lets a browser's OPTIONS pass and keeps the answer back, so that the
//                   browser doesn't send its file yet
//   release()       hands the browser the answer
//   preflight()     the last OPTIONS as it went by: {request: [lines], answer: [lines]}
//   puts()          the Content-Length of each PUT a browser sent, since reset()
//   cutAfter(bytes) stalls a browser's connections once it has sent that many, breaks
//                   them STALL ms later, and every new one, until mend(). Without the
//                   stall the page has no time to report how far it came.
import net from 'node:net';

const STALL = 700;
const zero = () => ({browser: {toServer: 0, toClient: 0}, server: {toServer: 0, toClient: 0}});
const head = (d) => d.toString('latin1').split('\r\n\r\n')[0].split('\r\n');

export function countingProxy(port, target) {
  let totals = zero(), puts = [], preflight = null, held = null, limit = 0, broken = false;
  const browsers = new Set();
  const server = net.createServer((client) => {
    if (broken) return client.destroy();
    const up = net.connect(target, '127.0.0.1');
    let who = null, asked = null;
    const forward = (d) => {
      totals[who].toServer += d.length;
      if (!up.write(d)) { client.pause(); up.once('drain', () => { if (!broken) client.resume(); }); }
      if (limit && !broken && who === 'browser' && totals.browser.toServer >= limit) {
        broken = true;
        for (const c of browsers) c.pause();
        setTimeout(() => { for (const c of browsers) c.destroy(); }, STALL);
      }
    };
    client.on('data', (d) => {
      const start = d.subarray(0, 8).toString('latin1');
      if (!who) { who = head(d).some((l) => /^user-agent: mozilla/i.test(l)) ? 'browser' : 'server'; if (who === 'browser') browsers.add(client); }
      if (who === 'browser' && start === 'OPTIONS ') asked = {request: head(d)};
      if (who === 'browser' && start.startsWith('PUT ')) puts.push(Number(head(d).find((l) => /^content-length:/i.test(l))?.split(':')[1]));
      forward(d);
    });
    up.on('data', (d) => {
      const back = () => {
        totals[who ?? 'server'].toClient += d.length;
        if (!client.write(d)) { up.pause(); client.once('drain', () => up.resume()); }
      };
      if (!asked) return back();
      preflight = {...asked, answer: head(d)};
      asked = null;
      if (held) held.push(back); else back();
    });
    for (const [a, b] of [[client, up], [up, client]]) { a.on('end', () => b.end()); a.on('error', () => b.destroy()); a.on('close', () => { browsers.delete(client); b.destroy(); }); }
  });
  const proxy = {
    counts: () => totals, preflight: () => preflight, puts: () => puts,
    reset: () => { totals = zero(); puts = []; },
    hold: () => { held = []; preflight = null; },
    release: () => { const go = held ?? []; held = null; go.forEach((f) => f()); },
    cutAfter: (bytes) => { limit = bytes; },
    mend: () => { limit = 0; broken = false; },
  };
  return new Promise((ok, no) => server.once('error', no).listen(port, '127.0.0.1', () => ok(proxy)));
}
