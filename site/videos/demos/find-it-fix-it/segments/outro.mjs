// The count: every finding on the board turns to its fix commits and the
// test files they touch.
import {open, must} from './lib.mjs';

export default async function run(d) {
  const t = await open(d);
  await t.board([], {cover: false});
  await d.stage();
  const o1 = d.say('o1', {wait: false}); // the line lands as the cards turn
  const counts = await d.cf().evaluate(() => window.board.fix(2400));
  must(counts.fixed === 55 && counts.total === 55 && counts.tested === 55, `every finding has a fix commit and a test (${JSON.stringify(counts)})`);
  // Close enough to read: the first row of cards, then the totals.
  const cards = d.cf().locator('.card');
  await d.frame([cards.nth(0), cards.nth(2)], {pad: 30, ms: 900, max: 2.2});
  await d.sleep(1600);
  await d.frame([d.cf().locator('header')], {pad: 30, ms: 800, max: 1.5});
  await o1;
  await d.hold('payoff: 55 fixed, 55 with tests', 900);
  d.mark('tagline');
}
