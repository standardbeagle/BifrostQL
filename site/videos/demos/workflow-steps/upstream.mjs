// Upstream for workflow-steps: the engine spawns this, waits for the frame
// page on PORT, records, then SIGTERMs it. The Shop database of the quickstart
// film with a payments table, and a host that runs one workflow file from a
// route of its own.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {sourcePage, terminalPage} from '../../stage/console-page.mjs';
import {runClient} from '../../stage/doors.mjs';
import {runUpstream} from '../../stage/stage.mjs';
import {signedInStage} from '../../stage/signed-in.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const HOST = 'site/videos/hosts/WorkflowHost';
const PROGRAM = path.join(here, '..', '..', 'hosts', 'WorkflowHost', 'Program.cs');
const WORKFLOWS = path.join(here, 'workflows.json');
const PORTS = {frame: Number(process.env.PORT || 5491), host: 5493};
const CALL = `curl http://127.0.0.1:${PORTS.host}/orders/4/pay -H "Authorization: Bearer $TOKEN" --json '{"amount": 64.50}'`;

await runUpstream('workflow-steps', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  const {host} = await signedInStage(stage, {
    name: 'Shop', port: PORTS.host, project: HOST,
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'payments.sql')],
    metadata: [], people: {ana: {role: 'accounts'}}, settings: {Workflows: {File: WORKFLOWS}},
  });
  // The app's own route, called with the curl command the film shows. Ana's token
  // is in the command's environment, never on the screen; the status is asked for
  // on the side, as curl doesn't print it by itself.
  const TOKEN = stage.headersOf.ana.Authorization.replace(/^Bearer /, '');
  stage.actions['pay-command'] = async () => ({cmd: CALL});
  stage.actions['pay-order'] = async () => {
    const r = runClient(CALL, 'bash', ['-c', `${CALL} -sS -w '\\n%{http_code}'`], {env: {TOKEN}});
    const [status, body] = [r.out.split('\n').pop(), r.out.split('\n').slice(0, -1).join('\n')];
    return {status: Number(status), body};
  };

  // A file as it is on disk; the lines a take lights are found by their text.
  const file = (title, name, marks, from, to) => async () => {
    const text = fs.readFileSync(name, 'utf8'), all = text.split('\n');
    const line = (part) => {
      const n = all.findIndex((l) => l.includes(part)) + 1;
      if (!n) throw new Error(`${path.basename(name)} has no line with ${part}`);
      return n;
    };
    return {body: sourcePage(title, 'the BifrostQL host', text, [[line(from), to ? line(to) : all.length - 1]], {size: 16, mark: marks})};
  };
  stage.routes['/code'] = file('workflows.json', WORKFLOWS, ['"name": "payment"', '"action": "insert"', '"name": "paid"', '"from": "open"', '"amount": "{{'], '{');
  stage.routes['/program'] = file('Program.cs', PROGRAM, ['MapPost', 'RunAsync("pay-order"'], 'app.MapPost', '}).RequireAuthorization');
  stage.routes['/terminal'] = async () => ({body: terminalPage('Terminal', {size: 23})});
  stage.serveFrame(PORTS.frame, {main: '/sql', title: 'Shop'});
});
