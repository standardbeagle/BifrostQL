// A local stand-in for a payment provider: one Stripe-shaped event, signed the
// way Stripe signs (HMAC-SHA256 over "<time>.<body>"), sent to the webhook route.
//
//   node stand-in.mjs evt_1001 --order 1 --amount 313.00 [--secret wrong] [--print]
//
// The address and the endpoint's secret come from HOOK_URL and HOOK_SECRET;
// the secret is never printed. --print shows the event and sends nothing.
import crypto from 'node:crypto';
import {parseArgs} from 'node:util';

const {positionals: [id], values: {order, amount, secret = process.env.HOOK_SECRET, print}} = parseArgs({allowPositionals: true,
  options: {order: {type: 'string'}, amount: {type: 'string'}, secret: {type: 'string'}, print: {type: 'boolean'}}});
const event = {id, type: 'checkout.session.completed', data: {object: {id: `cs_test_${id}`, client_reference_id: order,
  payment_status: 'paid', amount_total: Math.round(Number(amount) * 100), currency: 'usd'}}};
if (print) { console.log(JSON.stringify(event)); process.exit(0); }

const url = process.env.HOOK_URL;
const body = JSON.stringify(event);
const t = Math.floor(Date.now() / 1000);
const v1 = crypto.createHmac('sha256', secret).update(`${t}.${body}`).digest('hex');
const res = await fetch(url, {method: 'POST', headers: {'Content-Type': 'application/json', 'Stripe-Signature': `t=${t},v1=${v1}`}, body});
console.log(`POST ${new URL(url).pathname}   order ${order}, paid ${amount} ${event.data.object.currency}`);
console.log(`Stripe-Signature: t=${t},v1=${v1.slice(0, 8)}…`);
console.log(`${res.status} ${await res.text() || '(empty answer)'}`);
