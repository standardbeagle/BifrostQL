// Upstream for ldap-directory: the engine spawns this, waits for the frame
// page on PORT, records, then SIGTERMs it.
//
// Off camera it builds the LDAP host (hosts/LdapDirectoryHost), creates the
// Shop database (the quickstart film's shop.sql plus db/staff.sql), makes this
// take's certificate and four passwords, and starts a real Grafana that signs
// people in over LDAP at the host.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {spawnSync} from 'node:child_process';
import {fileURLToPath} from 'node:url';
import {REPO, devToken, runUpstream} from '../../stage/stage.mjs';
import {loginSecrets, takeCertificate} from '../../stage/doors.mjs';
import {settingsPage, sourcePage, terminalPage} from '../../stage/console-page.mjs';
import {startGrafana} from './grafana.mjs';
import {large, sidePage, staffPage, twoListsPage} from './pages.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5411), host: 5412, ldaps: 5413, ldap: 5414, grafana: 5416};
const WORK = path.join(here, 'out', '.work', 'stage');
const HOST = 'site/videos/hosts/LdapDirectoryHost';
const BASE = 'dc=shop,dc=example';
const RULES = [
  `:root { ldap-base-dn: ${BASE} }`,
  'dbo.staff { ldap-object-class: inetOrgPerson; ldap-dn-template: uid={username},ou=people; ldap-attributes: uid=username,cn=full_name,mail=email; ldap-credential: password_hash; policy-actions: read; policy-read-deny: password_hash }',
  'dbo.teams { ldap-object-class: groupOfNames; ldap-dn-template: cn={name},ou=groups; ldap-attributes: cn=name,description=description; ldap-member: staff }',
];
const UPDATES = {
  move: "UPDATE team_members\nSET team_id = (\n  SELECT id FROM teams\n  WHERE name = 'managers')\nWHERE staff_id = (\n  SELECT id FROM staff\n  WHERE username = 'leo');",
  leave: "UPDATE staff\nSET active = 0\nWHERE username = 'priya';",
};

// What ASP.NET Core's PasswordHasher<T> stores for a password (Identity V3).
function aspHash(password) {
  const salt = crypto.randomBytes(16), iterations = 100000;
  const head = Buffer.alloc(13);
  head[0] = 1; head.writeUInt32BE(2, 1); head.writeUInt32BE(iterations, 5); head.writeUInt32BE(salt.length, 9);
  return Buffer.concat([head, salt, crypto.pbkdf2Sync(password, salt, iterations, 32, 'sha512')]).toString('base64');
}

await runUpstream('ldap-directory', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  const secrets = loginSecrets(['mia', 'leo', 'priya', 'grafana']);
  const staffSql = () => fs.readFileSync(path.join(here, 'db', 'staff.sql'), 'utf8').replace(/<hash:(\w+)>/g, (m, who) => (secrets[who] ? aspHash(secrets[who]) : m));
  const db = stage.database('sqlserver', 'shop', {name: 'Shop', schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), staffSql]});
  const rows = (sql) => db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`).split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim()).map((l) => l.split('\t'));

  const cert = takeCertificate(path.join(WORK, 'cert'));
  const signingKey = crypto.randomBytes(32).toString('hex');
  const bearer = {Issuer: 'shop-dev', Audience: 'shop-api'};
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: RULES, project: HOST,
    ports: [PORTS.ldaps, PORTS.ldap],
    settings: {BifrostQL: {DisableAuth: false}, JwtSettings: {Bearer: bearer}, LdapsPort: PORTS.ldaps, LdapPort: PORTS.ldap, Certificate: {Path: cert.pfx}},
    env: {JwtSettings__Bearer__SigningKey: signingKey, Certificate__Password: cert.password},
    readyHeaders: {Authorization: `Bearer ${devToken({sub: 'sam', issuer: bearer.Issuer, audience: bearer.Audience, key: signingKey})}`}});
  const grafana = await startGrafana(stage, {dir: path.join(WORK, 'grafana'), port: PORTS.grafana, ldaps: PORTS.ldaps, base: BASE, crt: cert.crt, secrets});

  // ldapsearch as typed: the command goes to a shell as the page shows it, with
  // this take's certificate trusted. No terminal is attached, so the client
  // reads the password from stdin after its own prompt, and the line break a
  // person's Enter key makes after the prompt is added here.
  stage.actions.ldapsearch = ({user, args, wrong = false}) => {
    const cmd = `ldapsearch -x -LLL -H ldaps://127.0.0.1:${PORTS.ldaps} \\\n  -D uid=${user},ou=people,${BASE} -W \\\n  -b ${BASE} ${args}`;
    const password = wrong ? crypto.randomBytes(9).toString('base64url') : secrets[user];
    const r = spawnSync('setsid', ['-w', 'bash', '-c', `${cmd} 2>&1`], {input: `${password}\n`, encoding: 'utf8', timeout: 20000, env: {...process.env, LDAPTLS_CACERT: cert.crt}});
    const prompt = 'Enter LDAP Password: ';
    if (!r.stdout.startsWith(prompt) || r.stdout.includes(password)) throw new Error(`ldapsearch: exit ${r.status}, no password prompt`);
    return {cmd, prompt, out: r.stdout.slice(prompt.length).trim(), status: r.status};
  };
  stage.actions.password = ({user}) => ({text: secrets[user]}); // for the sign-in form's password field only
  stage.actions.session = async ({user}) => ({cookies: await grafana.session(user)}); // signs in as the form does, off camera
  const inTeams = () => rows(`SELECT s.username, t.name, CAST(s.active AS int) FROM staff s
    JOIN team_members m ON m.staff_id = s.id JOIN teams t ON t.id = m.team_id ORDER BY s.id;`);
  stage.actions.side = () => ({rows: inTeams()});
  // In SQL Server itself; no BifrostQL surface is involved.
  stage.actions.update = ({name}) => ({sql: UPDATES[name], out: db.sql(`${UPDATES[name]}\nGO\n`).trim(), rows: inTeams()});

  const staff = () => rows("SELECT id, username, full_name, email, N'••••••••', CAST(active AS int) FROM staff ORDER BY id;");
  stage.routes['/staff'] = async () => ({body: staffPage({columns: ['id', 'username', 'full_name', 'email', 'password_hash', 'active'], staff: staff(),
    teams: rows(`SELECT t.id, t.name, t.description, STRING_AGG(s.username, ', ') WITHIN GROUP (ORDER BY s.id) FROM teams t
      JOIN team_members m ON m.team_id = t.id JOIN staff s ON s.id = m.staff_id GROUP BY t.id, t.name, t.description ORDER BY t.id;`)})});
  stage.routes['/two-lists'] = async () => ({body: twoListsPage(staff().filter((r) => r[1] !== 'grafana').map((r) => [r[1], r[2]]), 'priya')});
  // The host's own appsettings.json, the parts this film is about; the password masked.
  stage.routes['/config'] = async () => {
    const file = JSON.parse(fs.readFileSync(host.appsettings, 'utf8'));
    if (!RULES.every((r) => file.BifrostQL.Metadata.includes(r))) throw new Error("the host's appsettings.json has not all the rules");
    return {body: large(settingsPage('appsettings.json', 'the BifrostQL host', {ConnectionStrings: {bifrost: db.display},
      LdapsPort: file.LdapsPort, BifrostQL: {Metadata: file.BifrostQL.Metadata}}, {mark: RULES}), 20, 16)};
  };
  stage.routes['/terminal'] = async () => ({body: large(terminalPage('Terminal'), 27)});
  stage.routes['/side'] = async () => ({body: sidePage()});
  // The host's own source, one class at a time.
  const source = fs.readFileSync(path.join(REPO, HOST, 'StaffSignIn.cs'), 'utf8');
  const lineOf = (text, from = 0) => { const n = source.split('\n').findIndex((l, i) => i >= from && l.startsWith(text)); if (n < 0) throw new Error(`StaffSignIn.cs has no "${text}"`); return n + 1; };
  const classPage = (name, mark) => async () => {
    const start = lineOf(`public sealed class ${name}`);
    return {body: large(sourcePage('StaffSignIn.cs', 'your code, in the host', source, [[start, lineOf('}', start)]], {mark}), 20, 16)};
  };
  stage.routes['/store'] = classPage('StaffCredentialStore', ['SELECT password_hash, active']);
  stage.routes['/hasher'] = classPage('StaffPasswordHasher', ['public bool Verify', 'VerifyHashedPassword(', '!= PasswordVerificationResult']);

  const toml = grafana.toml.split('\n');
  const block = (from, n) => toml.slice(toml.indexOf(from), toml.indexOf(from) + n);
  Object.assign(stage.state, {grafana: grafana.url, toml: [...block('host = "127.0.0.1"', 2), null,
    ...block(`group_dn = "cn=managers,ou=groups,${BASE}"`, 2), null, ...block('group_dn = "*"', 2)]});
  stage.serveFrame(PORTS.frame, {main: `${grafana.url}/login`, title: 'Shop'});
});
