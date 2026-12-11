// The setup: the desktop app the hunt drove, then the hunt's ledger.
import {open, must} from './lib.mjs';

// The thirteen findings the film shows, in order.
export const SHOWN = ['H-34', 'H-36', 'H-42', 'H-43', 'H-24', 'H-27', 'H-26', 'H-54', 'H-29', 'H-01', 'H-02', 'H-23', 'H-53'];

export default async function run(d) {
  const t = await open(d);
  const {S} = t;
  // The frame opens on the after build's Product grid (solo), BugHunt on SQL Server.
  for (let i = 0; i < 300 && !(S()?.url() || '').startsWith(t.url('after', 'sqlserver')); i++) await d.sleep(100);
  await S().waitForSelector('td[data-col-id]', {timeout: 30000});
  await d.stage();
  const i1 = d.say('i1', {wait: false});
  await d.frame([S().locator('thead'), S().locator('tbody tr').nth(5)], {pad: 30, ms: 2200, max: 1.3});
  await d.unfocus({ms: 900});
  await i1;
  await t.board([], {cover: true});
  const b = await d.cf().evaluate(() => window.board.counts);
  must(b.total === 55 && b.p1 === 8 && t.st.findings.fixed === 55, `the hunt's counts (${JSON.stringify(b)}, ${JSON.stringify(t.st.findings)})`);
  const i2 = d.say('i2', {wait: false});
  await d.frame([d.cf().locator('header')], {pad: 30, ms: 900, max: 1.8});
  await d.sleep(1800);
  await d.unfocus({ms: 700});
  await d.cf().evaluate((x) => window.board.pick(x), SHOWN);
  must(await d.cf().locator('.card.on').count() === SHOWN.length, `${SHOWN.length} findings lifted`);
  // Close enough to read two of them.
  const card = (id) => d.cf().locator(`.card[data-id="${id}"]`);
  await d.frame([card('H-34'), card('H-36')], {pad: 40, ms: 800, max: 2});
  await i2;
  await d.unfocus({ms: 500});
  d.mark('end');
}
