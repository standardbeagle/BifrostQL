// Upstream for no-api-code: the quickstart's shop with a refunds table, behind
// hosts/BifrostHost (a Program.cs of fourteen lines and no endpoint of its
// own), with sign-in on and two people. The returns desk talks to /graphql only.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {REPO, runUpstream, signedIn} from '../../stage/stage.mjs';
import {sourcePage} from '../../stage/console-page.mjs';
import {deskPage} from './desk-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORT = Number(process.env.PORT || 5411);
const HOST = 'site/videos/hosts/BifrostHost';
const TABLES = `CREATE TABLE refunds (
  id INT IDENTITY PRIMARY KEY,
  order_id INT NOT NULL REFERENCES orders(id),
  amount DECIMAL(10,2) NOT NULL,
  reason NVARCHAR(200) NOT NULL);
CREATE TABLE pending_changes (id BIGINT IDENTITY(1,1) PRIMARY KEY, [table] NVARCHAR(256) NOT NULL, op NVARCHAR(16) NOT NULL, intended_payload NVARCHAR(MAX) NOT NULL,
  requester NVARCHAR(256) NOT NULL, tenant NVARCHAR(256) NULL, requester_context NVARCHAR(MAX) NOT NULL, state NVARCHAR(32) NOT NULL, approver NVARCHAR(256) NULL,
  decided_at DATETIMEOFFSET NULL, reason NVARCHAR(MAX) NULL);
GO
`;
export const RULES = [
  'dbo.* { policy-actions: read }',
  'dbo.orders { policy-actions: read,update }',
  'dbo.orders { state-column: status; initial-state: open; states: open,shipped,cancelled; transitions: open->shipped[clerk,manager]|open->cancelled[manager] }',
  'dbo.refunds { policy-actions: read,create }',
  'dbo.refunds.amount { min: 1; max: 200 }',
  'dbo.refunds { approval: enabled; approver-role: manager; self-approve: false }',
  'dbo.pending_changes { policy-actions: read[manager] }',
];

await runUpstream('no-api-code', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  stage.build({projects: [HOST]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop', schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), TABLES]});
  const people = signedIn({issuer: 'shop', audience: 'returns', people: {
    omar: {name: 'Omar', roles: ['clerk']}, ruth: {name: 'Ruth', roles: ['manager']},
  }});
  const app = await stage.startHost('app', {db, port: PORT + 1, project: HOST, metadata: RULES, ...people.host, readyHeaders: people.headers.ruth});
  stage.consoleActions({db, graphql: app.graphql, people});
  const program = fs.readFileSync(path.join(REPO, HOST, 'Program.cs'), 'utf8').replace(/\r/g, '').trimEnd();
  stage.routes['/server'] = async () => ({body: sourcePage('Program.cs', 'the whole server', program, [[1, program.split('\n').length]], {size: 24, mark: ['AddBifrostQL', 'UseBifrostQL']})});
  stage.actions.counts = async () => ({program: program.split('\n').length, rules: RULES.length});
  const rules = RULES.map((r) => r.replace(/; (?=\w[\w-]*:)/g, ';\n    ').replace('transitions: ', 'transitions:\n      ')).join('\n');
  stage.routes['/rules'] = async () => ({body: sourcePage('appsettings.json', 'BifrostQL:Metadata, seven rules, broken over lines to fit', rules, [[1, rules.split('\n').length]], {size: 23, mark: ['open->shipped', 'max: 200', 'approver-role', 'self-approve']})});
  stage.routes['/omar'] = async () => ({body: deskPage('omar', 'Omar', 'clerk')});
  stage.routes['/ruth'] = async () => ({body: deskPage('ruth', 'Ruth', 'manager')});
  stage.routes['/omar-refund'] = async () => ({body: deskPage('omar', 'Omar', 'clerk', true)});
  stage.routes['/ruth-refund'] = async () => ({body: deskPage('ruth', 'Ruth', 'manager', true)});
  stage.serveFrame(PORT, {main: '/omar', title: 'Returns desk'});
});
