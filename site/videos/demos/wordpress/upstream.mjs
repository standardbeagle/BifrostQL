// Upstream for the wordpress film: a real WordPress (the official image, its
// own installer, posts written with WP-CLI) on the shared MySQL test container,
// and the repository's host on the same database with one rule list.
//   rest      {path}: a request to WordPress's own REST API, as it answers
//   graphql   {query}: a request to BifrostQL
//   anonymous the same request without the sign-in: the status it gets
import path from 'node:path';
import {spawnSync} from 'node:child_process';
import {fileURLToPath} from 'node:url';
import {runUpstream, signedIn, ENGINES} from '../../stage/stage.mjs';
import {consolePage, sourcePage} from '../../stage/console-page.mjs';
import {trailsPage} from './trails-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORT = Number(process.env.PORT || 5401), WP_PORT = PORT + 2;
const IMAGE = 'wordpress:php8.3-apache', CLI = 'wordpress:cli-php8.3', NAME = 'bifrost-film-wordpress';
const docker = (...args) => {
  const r = spawnSync('docker', args, {encoding: 'utf8', maxBuffer: 16 << 20});
  if (r.status !== 0) throw new Error(`docker ${args[0]} failed: ${r.stderr.slice(-1500)}`);
  return r.stdout.trim();
};
// Closed, except for reading the three tables the trail finder needs.
export const RULES = [
  ':root { policy-default: deny }',
  '*.wp_posts { policy-actions: read; policy-read-deny: post_password }',
  '*.wp_postmeta { policy-actions: read }',
  '*.wp_users { policy-actions: read; policy-read-deny: user_email }',
];

await runUpstream('wordpress', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  stage.build({projects: ['src/BifrostQL.Host']});
  for (const image of [IMAGE, CLI]) docker('pull', '-q', image);
  const db = stage.database('mysql', 'wordpress', {name: 'wordpress'});
  const mysql = ENGINES.mysql;
  const net = docker('inspect', '-f', '{{range $k, $v := .NetworkSettings.Networks}}{{$k}}{{end}}', mysql.container);
  spawnSync('docker', ['rm', '-f', NAME]);
  const env = ['-e', `WORDPRESS_DB_HOST=${mysql.container}`, '-e', `WORDPRESS_DB_USER=${mysql.user}`, '-e', `WORDPRESS_DB_PASSWORD=${mysql.password}`, '-e', `WORDPRESS_DB_NAME=${db.name}`];
  const site = `http://127.0.0.1:${WP_PORT}`;
  await stage.spawn('wordpress', 'docker', ['run', '--rm', '--name', NAME, '--label', 'bifrost-film=wordpress', '--memory', '768m', '--cpus', '1',
    '--network', net, '-p', `127.0.0.1:${WP_PORT}:80`, ...env, IMAGE],
  {ready: async () => { try { return (await fetch(`${site}/wp-admin/install.php`)).ok; } catch { return false; } }});
  const wp = (...args) => docker('run', '--rm', '--label', 'bifrost-film=wordpress', '--memory', '512m', '--network', net, '--volumes-from', NAME, '--user', '33:33', ...env, CLI, 'wp', ...args);
  wp('core', 'install', `--url=${site}`, '--title=Ridge & River', '--admin_user=tom', '--admin_password=film-only', '--admin_email=tom@example.com', '--skip-email');
  wp('user', 'update', 'tom', '--display_name=Tom Okafor', '--nickname=Tom Okafor');
  // Quick Edit offers "Published" only when the draft's time has passed on the browser's clock.
  wp('option', 'update', 'timezone_string', Intl.DateTimeFormat().resolvedOptions().timeZone);
  wp('post', 'delete', '1', '2', '3', '--force');
  const post = (title, text, status, meta, date) => wp('post', 'create', '--porcelain', `--post_title=${title}`, `--post_content=<p>${text}</p>`, `--post_status=${status}`, '--post_author=1', ...(date ? [`--post_date=${date} 08:00:00`] : []), `--meta_input=${JSON.stringify(meta)}`);
  post('Alder Ridge at sunrise', 'Start at the north gate and follow the ridge. The last kilometer is steep.', 'publish', {trail_km: '8.5', trail_difficulty: 'hard'}, '2026-09-04');
  post('Three Bridges loop', 'A flat walk along the river, with a bench at every bridge.', 'publish', {trail_km: '5', trail_difficulty: 'easy'}, '2026-08-28');
  post('Pine Hollow to the lake', 'Shade most of the way. Bring water, the spring is dry in August.', 'publish', {trail_km: '11', trail_difficulty: 'moderate'}, '2026-09-01');
  post('Autumn route', 'Nine kilometers through the beech woods and back along the river.', 'draft', {trail_km: '9', trail_difficulty: 'moderate'});
  post('Winter closures', 'The north gate closes with the first snow. Dates to follow.', 'draft', {});

  const people = signedIn({issuer: 'ridge-and-river', audience: 'trails', people: {finder: {name: 'Trail finder', roles: []}}});
  const app = await stage.startHost('app', {db, port: PORT + 1, provider: 'mysql', metadata: RULES, ...people.host, readyHeaders: people.headers.finder});
  const ask = (query, headers) => fetch(app.graphql, {method: 'POST', headers: {'Content-Type': 'application/json', ...headers}, body: JSON.stringify({query})});
  stage.actions.rest = async ({query}) => (await fetch(`${site}/?rest_route=${query.replace('?', '&')}`)).json();
  stage.actions.graphql = async ({query}) => (await ask(query, people.headers.finder)).json();
  stage.actions.anonymous = async ({query}) => ({status: (await ask(query, {})).status});
  stage.state.site = site;
  stage.routes['/trails'] = async () => ({body: trailsPage()});
  stage.routes['/rest'] = async () => ({body: consolePage({title: 'WordPress REST API'})});
  stage.routes['/console'] = async () => ({body: consolePage({title: 'GraphQL'})});
  const connection = db.display.replace(/((?:User Id|Username|Uid)=)[^;]*/i, '$1•••');
  const settings = JSON.stringify({ConnectionStrings: {bifrost: connection}, BifrostQL: {Provider: 'mysql', Metadata: RULES}}, null, 2);
  stage.routes['/settings'] = async () => ({body: sourcePage('appsettings.json', 'the database and the rules',
    settings, [[1, settings.split('\n').length]], {size: 22, mark: ['"bifrost"', 'policy-default', 'wp_posts', 'wp_postmeta', 'wp_users']})});
  stage.serveFrame(PORT, {main: `${site}/`, title: 'Ridge & River'});
});
