// A real Grafana for one take, signing people in over LDAP: the pinned image,
// on 127.0.0.1 only, with one ldap.toml that points at the BifrostQL host. The
// service account's password reaches it through its environment.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {spawnSync} from 'node:child_process';

const IMAGE = 'grafana/grafana:12.3.1';
const CONFIG = (port, base) => `[[servers]]
host = "127.0.0.1"
port = ${port}
use_ssl = true
start_tls = false
ssl_skip_verify = false
root_ca_cert = "/etc/grafana/bifrost-ca.crt"
bind_dn = "uid=grafana,ou=people,${base}"
bind_password = "\${GRAFANA_LDAP_BIND_PASSWORD}"
search_filter = "(uid=%s)"
search_base_dns = ["ou=people,${base}"]

[servers.attributes]
username = "uid"
name = "cn"
email = "mail"
member_of = "memberOf"

[[servers.group_mappings]]
group_dn = "cn=managers,ou=groups,${base}"
org_role = "Admin"

[[servers.group_mappings]]
group_dn = "*"
org_role = "Viewer"
`;

// {url, toml (the file Grafana reads), session(user) -> the cookies of a real sign-in}
export async function startGrafana(stage, {dir, port, ldaps, base, crt, secrets}) {
  fs.mkdirSync(dir, {recursive: true});
  const file = path.join(dir, 'ldap.toml');
  fs.writeFileSync(file, CONFIG(ldaps, base), {mode: 0o644});
  fs.chmodSync(crt, 0o644);
  const pull = spawnSync('docker', ['pull', '-q', IMAGE], {encoding: 'utf8', timeout: 300000});
  if (pull.status !== 0) throw new Error(`docker pull ${IMAGE}: ${pull.stderr}`);
  const settings = {
    GF_SERVER_HTTP_ADDR: '127.0.0.1', GF_SERVER_HTTP_PORT: String(port), GF_GRPC_SERVER_ADDRESS: '127.0.0.1:0',
    GF_SECURITY_ALLOW_EMBEDDING: 'true', // the film's frame page holds it in an iframe
    GF_AUTH_LDAP_ENABLED: 'true', GF_AUTH_LDAP_CONFIG_FILE: '/etc/grafana/ldap.toml',
    GF_ANALYTICS_REPORTING_ENABLED: 'false', GF_ANALYTICS_CHECK_FOR_UPDATES: 'false', GF_NEWS_NEWS_FEED_ENABLED: 'false',
    GF_PLUGINS_PREINSTALL_DISABLED: 'true',
  };
  const env = {GF_SECURITY_ADMIN_PASSWORD: crypto.randomBytes(18).toString('base64url'), GRAFANA_LDAP_BIND_PASSWORD: secrets.grafana};
  const url = `http://127.0.0.1:${port}`;
  // In the foreground: the stage's SIGTERM reaches the container through the docker client.
  await stage.spawn('grafana', 'docker', ['run', '--rm', '--network', 'host', '--memory', '1g',
    ...Object.entries(settings).flatMap(([k, v]) => ['-e', `${k}=${v}`]), ...Object.keys(env).flatMap((k) => ['-e', k]),
    '-v', `${file}:/etc/grafana/ldap.toml:ro`, '-v', `${crt}:/etc/grafana/bifrost-ca.crt:ro`, IMAGE],
  {env, timeoutMs: 180000, ready: () => fetch(`${url}/login`).then((r) => r.ok, () => false)});
  return {url, toml: fs.readFileSync(file, 'utf8'), async session(user) {
    const r = await fetch(`${url}/login`, {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({user, password: secrets[user]})});
    if (!r.ok) throw new Error(`Grafana refused ${user}: ${r.status}`);
    return r.headers.getSetCookie().map((c) => c.split(';')[0]).map((c) => ({name: c.slice(0, c.indexOf('=')), value: c.slice(c.indexOf('=') + 1), domain: '127.0.0.1', path: '/'}));
  }};
}
