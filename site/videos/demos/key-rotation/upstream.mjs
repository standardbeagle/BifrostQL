// Upstream for key-rotation: the engine spawns this, waits for the frame page
// on PORT, records, then SIGTERMs it.
//
// The shop with 1,200 customers, every address written through the API and so
// encrypted under key 1. The host is hosts/KeyRotationHost: two admin endpoints
// call the shipped RotateAsync and re-encryption sweep. `traffic-start` runs
// two readers and a writer that never pause; they check every answer, and
// `traffic` reports their counts. Dana answers customer mail (role support),
// Kim looks after the keys (role key-admin).
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {gql, runUpstream, signedIn} from '../../stage/stage.mjs';
import {consolePage} from '../../stage/console-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const WORK = path.join(here, 'out', '.work', 'stage');
const PORTS = {frame: Number(process.env.PORT || 5561), host: 5563};
const HOST = 'site/videos/hosts/KeyRotationHost';
const CUSTOMERS = 1200;
const RULE = 'dbo.customers.email { encrypt: aes-256-gcm; key-ref: config:pii; mask: email; unmask-role: support; blind-index: email_bidx }';
const FIRST = [['Ada Park', 'ada'], ['Ben Ortiz', 'ben'], ['Chloe Webb', 'chloe']];
const person = (id) => FIRST[id - 1] || [`Customer ${id}`, `c${id}`];
const mail = (id) => `${person(id)[1]}@example.com`;

await runUpstream('key-rotation', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop',
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, '..', 'encrypted-lookup', 'db', 'lookup.sql'),
      'DELETE FROM order_items; DELETE FROM orders; DELETE FROM customers; DBCC CHECKIDENT (customers, RESEED, 0);\nGO\n']});
  const people = signedIn({issuer: 'shop-dev', audience: 'shop-api', people: {
    dana: {name: 'Dana', roles: ['support']},
    kim: {name: 'Kim', roles: ['key-admin']},
  }});
  const keys = path.join(WORK, 'keys'); // a new root key every take: the old take's data keys go
  fs.rmSync(keys, {recursive: true, force: true});
  fs.mkdirSync(keys, {recursive: true});
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: [RULE], project: HOST,
    ...people.host, readyHeaders: people.headers.dana,
    env: {...people.host.env, Encryption__RootKey: crypto.randomBytes(32).toString('base64'), Encryption__KeyDirectory: keys}});
  const dana = (query) => gql(host.graphql, query, undefined, people.headers.dana);
  for (let at = 1; at <= CUSTOMERS; at += 100) {
    const rows = Array.from({length: 100}, (_, i) => `{ insert: { name: "${person(at + i)[0]}", email: "${mail(at + i)}" } }`);
    await dana(`mutation { customers_batch(actions: [${rows.join(', ')}]) }`);
  }
  if (!db.sql(`SET NOCOUNT ON; SELECT CONCAT(COUNT(*), '/', MAX(id)) FROM customers WHERE email LIKE 'AgEA%';\nGO\n`).includes(`${CUSTOMERS}/${CUSTOMERS}`)) throw new Error('every customer starts encrypted under key 1');
  const ada = () => db.sql("SET NOCOUNT ON; SELECT email, email_bidx FROM customers WHERE id = 1;\nGO\n").trim().split('\t');
  const adaBefore = ada();
  stage.consoleActions({db, graphql: host.graphql, people});

  // The shop's own traffic. Every read is compared with the address the row must
  // have; the writer stores the address again, as a customer form does.
  let load = null;
  const count = {reads: 0, lookups: 0, wrong: 0, writes: 0, failed: 0};
  const note = (kind, e) => { count[kind]++; console.log(`[traffic] ${kind}:`, e); };
  const reader = async () => {
    while (load.on) {
      const id = 1 + Math.floor(Math.random() * CUSTOMERS);
      try {
        const read = await dana(`{ customers(filter: { id: { _eq: ${id} } }) { data { email } } }`);
        count.reads++;
        if (read.customers.data[0]?.email !== mail(id)) note('wrong', JSON.stringify(read));
        const found = await dana(`{ customers(filter: { email: { _eq: "${mail(id)}" } }) { data { id } } }`);
        count.lookups++;
        if (found.customers.data.length !== 1 || found.customers.data[0].id !== id) note('wrong', JSON.stringify(found));
      } catch (e) { note('wrong', e.message); }
    }
  };
  const writer = async () => {
    while (load.on) {
      const id = 4 + Math.floor(Math.random() * (CUSTOMERS - 3)); // Ada, Ben and Chloe are left to the sweep
      try { await dana(`mutation { customers(update: { id: ${id}, email: "${mail(id)}" }) }`); count.writes++; } catch (e) { note('failed', e.message); }
      await new Promise((r) => setTimeout(r, 15));
    }
  };
  const report = () => ({columns: ['traffic', 'done', 'wrong'], rows: [
    {traffic: 'addresses read', done: count.reads, wrong: count.wrong},
    {traffic: 'lookups by address', done: count.lookups, wrong: count.wrong},
    {traffic: 'rows written', done: count.writes, wrong: count.failed}]});
  stage.actions['traffic-start'] = async () => { load = {on: true}; load.all = Promise.all([reader(), reader(), writer()]); return {ok: true}; };
  stage.actions['traffic'] = async () => ({...report(), count});
  stage.actions['traffic-stop'] = async () => { load.on = false; await load.all; return {...report(), count}; };

  // `request` on the page is the HTTP line itself: "POST /admin/keys/rotate".
  for (const [who, headers] of Object.entries(people.headers)) stage.actions[`admin-${who}`] = async ({query}) => {
    const [method, url] = query.trim().split(' ');
    const r = await fetch(host.url + url, {method, headers});
    const text = await r.text();
    return {status: r.status, ...(text ? JSON.parse(text) : {})};
  };
  stage.actions['ada'] = async () => {
    const now = ada(), short = (v) => `${v.slice(0, 22)}…`;
    return {columns: ['Ada', 'email', 'email_bidx'], rows: [{Ada: 'before', email: short(adaBefore[0]), email_bidx: short(adaBefore[1])},
      {Ada: 'now', email: short(now[0]), email_bidx: short(now[1])}], moved: now[0] !== adaBefore[0], sameLookup: now[1] === adaBefore[1]};
  };
  stage.actions['keys'] = async () => ({columns: ['file', 'key'], rows: fs.readdirSync(keys).filter((f) => !f.startsWith('.')).sort((a, b) => a.length - b.length)
    .map((f, i) => ({file: f, key: `${i + 1}`}))});
  stage.routes['/console'] = async () => ({body: consolePage({title: 'SQL Server'})});
  stage.serveFrame(PORTS.frame, {main: '/console', title: 'Shop'});
});
