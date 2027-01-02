// invoice-state: one continuous take on the stage's frame page. Every request
// is a real one, sent with the token of the person named on screen, and SQL
// Server is read again after it. The take stops when a claim does not hold.
//
//   1. Sam's script sets a paid invoice back to draft.
//   2. The report has no paid money left.
//   3. The rule in the host's own appsettings.json (the host restarts with it).
//   4. Ana puts the invoice right: sent, then paid.
//   5. Sam's script again: refused.
//   6. Ana tries the same: refused too.
//   7. What a paid and a sent invoice can become next.
//   8. The limit, and 9. the report at the end.
import {consoleTake, must, AMBER, RED} from '../../../stage/console-take.mjs';

const REPORT = `SELECT status,
  SUM(total) AS total
FROM invoices
GROUP BY status
ORDER BY status`;
const BACK = 'mutation {\n  invoices(update: { id: 1, status: "draft" })\n}';
const REPAIR = `mutation {
  sent: invoices(update: { id: 1, status: "sent" })
  paid: invoices(update: { id: 1, status: "paid" })
}`;
const NEXT = `{
  invoices(filter: { id: { _in: [1, 3] } }) {
    data { status _availableTransitions }
  }
}`;
const CUES = {report: 7000, states: 12200, moves: 15300, sent: 6200}; // ms into the line
const REFUSED = 'State transition is not permitted.';

export default async function run(d) {
  const c = await consoleTake(d, {colors: {ana: '#58a6ff', sam: '#d2a8ff'}});
  const {beat, cut} = c;
  const holds = (answer, want, what) => {
    const got = answer.rows.map((r) => `${r.status} ${Number(r.total).toFixed(2)}`).join(', ');
    must(got === want, `${what} (${got})`);
  };
  const WHOLE = 'draft 249.00, paid 313.00, sent 96.50';
  const refused = (a, what) => must(a.errors?.[0]?.message === REFUSED, `${what} (${JSON.stringify(a)})`);

  // --- 1. The damage -----------------------------------------------------------------------
  await c.both({who: 'sam', request: BACK, sql: REPORT, frac: 0.45});
  holds(await c.runSideUnseen(), WHOLE, 'the report before');
  await c.lightRows(['paid']);
  await d.stage();
  const opening = await c.open(0, 0, 880, 3600); // the request and the whole report stay in the picture
  const n1 = beat('n1');
  await opening.done;
  const back = await c.run();
  must(!back.errors && back.data.invoices === 1, `without a rule the update goes through (${JSON.stringify(back)})`);
  await n1.at(CUES.report - 700);
  await c.look(0, 0, 1280); // the report's own Run button is at the right edge
  holds(await c.runSide(), 'draft 562.00, sent 96.50', 'no paid invoice is left');
  await n1.said;

  // --- 2. What it costs ------------------------------------------------------------------------
  const n2 = beat('n2');
  await c.lightRows(['draft'], RED);
  const guarded = c.stage.act('guard'); // the host restarts while the voice explains
  await n2.said;
  await guarded;

  // --- 3. The rule ----------------------------------------------------------------------------
  await cut(() => c.settings());
  const n3 = beat('n3');
  await n3.at(CUES.states);
  await c.light(['states: draft,sent,paid,void']);
  await n3.at(CUES.moves);
  await c.light(['draft->sent', 'sent->paid', 'draft->void', 'sent->void'], AMBER); // none starts at paid
  await n3.said;

  // --- 4. Ana puts it right ----------------------------------------------------------------------
  await cut(() => c.both({who: 'ana', request: REPAIR, sql: REPORT}));
  const n4 = beat('n4');
  await n4.at(700);
  const repaired = await c.run();
  must(!repaired.errors && repaired.data.sent === 1 && repaired.data.paid === 1, `Ana moves it to sent and paid (${JSON.stringify(repaired)})`);
  holds(await c.runSide(), WHOLE, 'the paid money is back');
  await c.lightRows(['paid']);
  await n4.said;

  // --- 5. The same script again ---------------------------------------------------------------------
  await cut(() => c.ask('sam', BACK));
  const n5 = beat('n5');
  await n5.at(900);
  refused(await c.run(), "Sam's script is refused");
  await c.light(REFUSED, RED);
  holds(await c.runSide(), WHOLE, 'nothing changed');
  await c.lightRows(['paid']);
  await n5.said;

  // --- 6. It isn't the role -----------------------------------------------------------------------------
  await cut(() => c.ask('ana', BACK));
  const n6 = beat('n6');
  await n6.at(900);
  refused(await c.run(), 'Ana is refused too');
  await c.light(REFUSED, RED);
  await n6.said;

  // --- 7. What can come next -------------------------------------------------------------------------------
  await cut(() => c.graphql('ana', NEXT, {claims: true}));
  const n7 = beat('n7');
  await n7.at(700);
  const answer = await c.run();
  const next = answer.data.invoices.data.map((r) => `${r.status}: ${r._availableTransitions.join(' ')}`).join(', ');
  must(next === 'paid: , sent: paid void', `the moves each invoice has (${next})`);
  await c.light(['"_availableTransitions": []'], AMBER);
  await n7.at(CUES.sent);
  const shown = JSON.stringify(answer, null, 2), from = shown.lastIndexOf('"_availableTransitions"');
  await c.light([shown.slice(from, shown.indexOf(']', from) + 1)]);
  await n7.said;

  // --- 8. The limit, over the report's own statement ------------------------------------------------------------------
  await cut(() => c.sql(REPORT));
  await beat('n8').said;

  // --- 9. The report now -----------------------------------------------------------------------------------------
  const n9 = beat('n9');
  holds(await c.run(), WHOLE, 'the report at the end');
  await c.look(0, 0, 800, 900);
  await c.lightRows(['paid']);
  await n9.said;
  await d.sleep(700);
  d.mark('tagline');
}
