// server-says-no: one continuous take on the stage's frame page. Every request
// is a real one, sent with Sam's token. The take stops when a claim does not hold.
//
//   1. No rules yet: Sam's import puts a customer "x" with email "none" in.
//   2. What that row costs.
//   3. Two rules in the host's own appsettings.json (the host restarts with them).
//   4. The same request again: one answer names everything that is wrong.
//   5. The corrected customer goes in.
//   6. A name longer than its column is refused without a rule.
//   7. A client reads the same rules beforehand.
//   8. SQL Server at the end.
import {consoleTake, must, RED} from '../../../stage/console-take.mjs';

const CUSTOMERS = 'SELECT id, name, email FROM customers';
const COLUMNS = `SELECT COLUMN_NAME AS name, DATA_TYPE AS type,
  CHARACTER_MAXIMUM_LENGTH AS length
FROM INFORMATION_SCHEMA.COLUMNS
WHERE TABLE_NAME = 'customers'`;
const add = (name, email) => `mutation {
  customers(insert: {
    name: "${name}"
    email: "${email}"
  })
}`;
const LONG = 'The Northern Lakes and Mountains Outdoor Equipment Rental, Repair and Guided Tours Company of Upper Michigan';
const TOO_LONG = 'name must be at most 100 characters.';
const BOTH = 'name must be at least 2 characters. email must be a valid email address.';
const RULES = `{
  _dbSchema(graphQlName: "customers") {
    columns { graphQlName minLength maxLength inputType }
  }
}`;

export default async function run(d) {
  const c = await consoleTake(d, {colors: {sam: '#58a6ff'}});
  const {beat, cut} = c;
  const refused = {hero: {path: 'errors.0.message', label: 'refused'}};
  const refuses = async (words, what) => {
    const a = await c.run();
    must(a.errors?.length === 1 && a.errors[0].message === words, `${what} (${JSON.stringify(a)})`);
    await c.light(words, RED);
  };
  const names = (answer, want, what) => {
    const got = answer.rows.map((r) => r.name).join(', ');
    must(got === want, `${what} (${got})`);
  };

  // --- 1. The bad row goes in -----------------------------------------------------------------
  await c.both({who: 'sam', request: add('x', 'none'), sql: CUSTOMERS});
  names(await c.runSideUnseen(), 'Ada Park, Ben Ortiz, Chloe Webb', 'the customers at the start');
  await d.stage();
  const opening = await c.openOn('main');
  const n1 = beat('n1');
  await opening.done;
  const bad = await c.run();
  must(!bad.errors && bad.data.customers === 4, `without rules the row goes in (${JSON.stringify(bad)})`);
  await n1.at(4200);
  await c.look(640, 0, 640);
  names(await c.runSide(), 'Ada Park, Ben Ortiz, Chloe Webb, x', 'the bad customer is stored');
  await c.lightRows([4], RED);
  await n1.said;

  // --- 2. What it costs ---------------------------------------------------------------------------
  const n2 = beat('n2');
  const ruled = c.stage.act('add-rules'); // the host restarts while the voice explains
  await n2.said;
  await ruled;

  // --- 3. The rules ----------------------------------------------------------------------------------
  await cut(() => c.settings());
  const n3 = beat('n3');
  await n3.at(12200);
  await c.mark(0);
  await n3.at(15000);
  await c.mark(1);
  await n3.said;

  // --- 4. The same request again ------------------------------------------------------------------------
  await cut(() => c.graphql('sam', add('x', 'none'), refused));
  const n4 = beat('n4');
  await n4.at(2600);
  await refuses(BOTH, 'one answer names both');
  await n4.said;

  // --- 5. Corrected ---------------------------------------------------------------------------------------
  await cut(() => c.both({who: 'sam', request: add('Ana Lind', 'ana@example.com'), sql: CUSTOMERS}));
  const n5 = beat('n5');
  const added = await c.run();
  must(!added.errors && added.data.customers === 5, `the corrected customer goes in (${JSON.stringify(added)})`);
  names(await c.runSide(), 'Ada Park, Ben Ortiz, Chloe Webb, x, Ana Lind', 'the new customer is stored');
  await c.lightRows([5]);
  await n5.said;

  // --- 6. What the column already says ----------------------------------------------------------------------
  await cut(async () => {
    await c.both({who: 'sam', request: add(LONG, 'hello@example.com'), sql: COLUMNS});
    const cols = await c.runSideUnseen();
    must(cols.rows.some((r) => r.name === 'name' && r.type === 'nvarchar' && Number(r.length) === 100), `the name column holds 100 (${JSON.stringify(cols.rows)})`);
  });
  const n6 = beat('n6');
  await n6.at(5000);
  await refuses(TOO_LONG, 'a name longer than its column');
  await c.lightRows(['name']);
  await n6.said;

  // --- 7. The rules, beforehand --------------------------------------------------------------------------------
  await cut(() => c.graphql('sam', RULES));
  const n7 = beat('n7');
  await n7.at(600);
  const schema = await c.run();
  const col = (name) => (schema.data?._dbSchema?.flatMap?.((t) => t.columns) ?? []).find((x) => x.graphQlName === name);
  must(col('name')?.minLength === 2 && col('name').maxLength === 100 && col('email')?.inputType === 'email',
    `a client reads the rules (${JSON.stringify(schema)})`);
  await c.light(['"minLength": 2', '"maxLength": 100', '"inputType": "email"']);
  await d.sleep(600); // the last lines of the answer, clear of the edge
  await c.cf().evaluate(() => { const r = document.querySelector('#res'); r.scrollTo({top: r.scrollHeight, behavior: 'smooth'}); });
  await n7.said;

  // --- 8. What it doesn't reach ------------------------------------------------------------------------------------
  await cut(() => c.sql(CUSTOMERS));
  const n8 = beat('n8');
  names(await c.run(), 'Ada Park, Ben Ortiz, Chloe Webb, x, Ana Lind', 'the customers at the end');
  await c.look(0, 0, 800, 900);
  await c.lightRows([4], RED);
  await n8.said;
  await d.sleep(500);
  d.mark('tagline');
}
