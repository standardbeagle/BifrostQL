// sign-in-mfa: one continuous take on the stage's frame page.
//
//   1. The shop's app_users table, and the host's Program.cs.
//   2. Ada's right password asks her to enroll; orders still answers 401. She
//      enrolls and gets her recovery codes.
//   3. Orders of her own warehouse, and a write stamped with her I.D.
//   4. Out and in again with the next code; the old cookie is refused.
//   5. What SQL Server holds: a sealed secret and the audit table.
//
// The take stops when an answer is not the one the narration claims.
import {beat, consoleIn, cut, showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const ADA = {name: 'Ada', role: 'packer', color: '#39c5cf'};
const ORDERS = '{\n  orders(sort: [id_asc]) { data { id tenant_id status } }\n}';
const PASSWORD = 'POST /auth/login\n{ "login": "ada@example.com", "password": "••••••••" }';

// Asked before the recording starts: the film opens on this answer.
export const setup = (d) => consoleIn(d, () => d.cf()).first({title: 'SQL Server', endpoint: 'Shop', action: 'sql-rows',
  request: "SELECT id, email, tenant_id, roles, CONCAT(LEFT(password_hash, 12), '...') AS password_hash\nFROM app_users ORDER BY id;"}, {width: 1260});

export default async function run(d) {
  const stage = stageClient(d);
  const page = `${stage.base}/console`;
  const main = consoleIn(d, () => d.cf());
  const light = (i) => d.cf().evaluate((k) => window.mark(k), i);
  const http = (request, more = {}) => ({title: 'Sign-in', endpoint: "from the shop's own page", caller: ADA, action: 'http-ada', request, ...more});
  const graphql = (request, more = {}) => ({title: 'GraphQL', endpoint: 'POST /graphql', caller: ADA, action: 'graphql-ada', request, ...more});
  const status = {hero: {path: 'status', label: 'HTTP', small: true}};
  const refused = {hero: {path: 'status', label: 'HTTP', bad: true, small: true}};

  // --- 1. The table and the host -----------------------------------------------------------
  await main.open(null, {ms: 5000});
  const users = d.prep;
  const n1 = beat(d, 'n1');
  must(users.rows.length === 2 && users.rows[1].email === 'ada@example.com', `the shop has its own users table (${JSON.stringify(users)})`);
  await n1.said;
  await cut(d, () => showMain(d, `${stage.base}/program`, () => !!document.querySelector('[data-mark="3"]'), {cover: false}));
  const n2 = beat(d, 'n2');
  await n2.at(6000);
  await light(0);
  await n2.at(8000);
  await light(1);
  await n2.said;
  const n3 = beat(d, 'n3');
  await n3.at(2600);
  await light(3);
  await n3.at(4800);
  await light(2);
  await n3.said;

  // --- 2. The right password isn't enough ---------------------------------------------------
  await cut(d, async () => {
    await showMain(d, `${page}?ada`, () => typeof window.consoleSet === 'function', {cover: false});
    await main.set(http(PASSWORD));
  });
  const n4 = beat(d, 'n4');
  await n4.at(3600);
  const first = await main.click();
  must(JSON.stringify(first).includes('mfa-enrollment-required'), `the password alone asks for enrolment (${JSON.stringify(first)})`);
  await n4.at(7200);
  await main.set(graphql(ORDERS, refused));
  const closed = await main.run();
  must(closed.status === 401, `orders stays closed (${JSON.stringify(closed)})`);
  await n4.said;

  await main.set(http('POST /auth/mfa/enroll\n{}'));
  const n5 = beat(d, 'n5');
  await n5.at(700);
  const enroll = await main.run();
  must(enroll.otpAuthUri?.startsWith('otpauth://totp/Shop:'), `enrolling gives a secret and an address (${JSON.stringify(enroll)})`);
  await n5.at(5400);
  await main.set(http(`POST /auth/mfa/enroll/confirm\n{ "code": "${(await stage.act('code-first')).code}" }`));
  const codes = await main.click();
  must(codes.status === 200 && codes.recoveryCodes?.length === 10, `ten recovery codes (${JSON.stringify(codes.status)})`);
  await n5.said;
  await d.hold('payoff: enrolled', 500);

  // --- 3. Her orders ------------------------------------------------------------------------
  await main.set(graphql(ORDERS, {rows: [{path: 'data.orders.data', title: 'orders'}]}));
  const n6 = beat(d, 'n6');
  await n6.at(1800);
  const orders = await main.run();
  must(orders.data?.orders.data.map((o) => o.id).join() === '1,3,4' && orders.data.orders.data.every((o) => o.tenant_id === 'north'), `she gets north's three orders (${JSON.stringify(orders)})`);
  await n6.at(8800);
  await main.set(graphql('mutation {\n  orders(update: { id: 1, status: "packed" })\n}',
    {hero: {path: 'data.orders', label: 'order changed', small: true}, check: {sql: 'SELECT updated_by FROM orders WHERE id = 1', column: 'updated_by', label: 'SQL Server · updated_by'}}));
  const packed = await main.run();
  must(!packed.errors && await main.checked() === '2', `the write carries her id (${JSON.stringify(packed)})`);
  await n6.said;

  // --- 4. Out and in again --------------------------------------------------------------------
  await main.set(http('POST /auth/logout', status));
  const n7 = beat(d, 'n7');
  await n7.at(300);
  must((await main.run()).status === 204, 'she signs out');
  await n7.at(2300);
  await main.set(http(PASSWORD));
  const again = await main.run();
  must(again.challenge && again.cookie === 'none', `her password gives a challenge and no cookie (${JSON.stringify(Object.keys(again))})`);
  const verify = async (code, more) => http(`POST /auth/mfa/verify\n{\n  "challenge": "${again.challenge}",\n  "code": "${(await stage.act(code)).code}"\n}`, more);
  await n7.at(6700);
  await main.set(await verify('code-again', refused));
  const reused = await main.run();
  must(reused.status === 401, `her first code is used up (${JSON.stringify(reused)})`);
  await n7.at(8600);
  await main.set(await verify('code-next', status));
  const inside = await main.run();
  must(inside.status === 204 && inside.cookie === 'set', `the next code opens her session (${JSON.stringify(inside)})`);
  await n7.said;

  await main.set({...graphql(ORDERS, refused), caller: {name: 'Old cookie', role: 'a copy', color: '#ff7b72'}, action: 'graphql-copy'});
  const n8 = beat(d, 'n8');
  await n8.at(900);
  const old = await main.click();
  must(old.status === 401, `the copied cookie is refused (${JSON.stringify(old)})`);
  must((await stage.act('graphql-ada', {query: ORDERS})).data?.orders.data.length === 3, 'while her new session works');
  await n8.said;

  // --- 5. In the database -------------------------------------------------------------------------
  await main.set({title: 'SQL Server', endpoint: 'Shop', action: 'stored', request: 'SELECT secret_envelope, recovery_code_hashes\nFROM _bifrost_auth_mfa;'});
  const n9 = beat(d, 'n9');
  await n9.at(600);
  const stored = await main.run();
  must(!stored.readable, 'neither the secret nor a recovery code can be read in the table');
  await n9.at(4900);
  await main.set({title: 'SQL Server', endpoint: 'Shop', action: 'sql-rows', request: 'SELECT kind, outcome, reason\nFROM _bifrost_auth_audit ORDER BY occurred_at;'});
  const audit = await main.run();
  must(['MfaEnrollmentStarted', 'MfaEnabled', 'Logout', 'MfaChallengeIssued', 'MfaFailed', 'MfaSucceeded'].every((k) => audit.rows.some((r) => r.kind === k)), `the audit table has a line for each step (${JSON.stringify(audit.rows)})`);
  await n9.at(7000);
  await main.set(graphql('{\n  _bifrost_auth_sessions { data { user_id } }\n}', {hero: {label: 'not served'}}));
  const hidden = await main.run();
  must(hidden.errors?.[0].message.startsWith("Cannot query field '_bifrost_auth_sessions'"), `GraphQL doesn't serve them (${JSON.stringify(hidden)})`);
  await n9.said;
  await d.hold('payoff: sealed, audited, not served', 500);
  d.mark('tagline');
}
