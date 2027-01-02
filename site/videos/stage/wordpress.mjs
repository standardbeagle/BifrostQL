// A real WordPress for a film: the official image with its own installer, on
// the shared MySQL test container, holding the hiking blog Ridge & River: three
// published posts and two drafts by Tom Okafor, written with WP-CLI.
//
//   const {db, site, wp, docker} = await startWordPress(stage, {name: 'wordpress', port: 5403});
//
// The take's half is openWordPress(d, site): Tom signs in, and the film's frame
// can then show the pages of WordPress's own admin.
import {spawnSync} from 'node:child_process';
import {ENGINES} from './stage.mjs';

const IMAGE = 'wordpress:php8.3-apache', CLI = 'wordpress:cli-php8.3';
const docker = (...args) => {
  const r = spawnSync('docker', args, {encoding: 'utf8', maxBuffer: 16 << 20});
  if (r.status !== 0) throw new Error(`docker ${args[0]} failed: ${r.stderr.slice(-1500)}`);
  return r.stdout.trim();
};

export async function startWordPress(stage, {name, port}) {
  const container = `bifrost-film-${name}`, label = `bifrost-film=${name}`;
  for (const image of [IMAGE, CLI]) docker('pull', '-q', image);
  const db = stage.database('mysql', 'wordpress', {name: 'wordpress'});
  const mysql = ENGINES.mysql;
  const net = docker('inspect', '-f', '{{range $k, $v := .NetworkSettings.Networks}}{{$k}}{{end}}', mysql.container);
  spawnSync('docker', ['rm', '-f', container]);
  const env = ['-e', `WORDPRESS_DB_HOST=${mysql.container}`, '-e', `WORDPRESS_DB_USER=${mysql.user}`, '-e', `WORDPRESS_DB_PASSWORD=${mysql.password}`, '-e', `WORDPRESS_DB_NAME=${db.name}`];
  const site = `http://127.0.0.1:${port}`;
  await stage.spawn('wordpress', 'docker', ['run', '--rm', '--name', container, '--label', label, '--memory', '768m', '--cpus', '1',
    '--network', net, '-p', `127.0.0.1:${port}:80`, ...env, IMAGE],
  {ready: async () => { try { return (await fetch(`${site}/wp-admin/install.php`)).ok; } catch { return false; } }});
  const wp = (...args) => docker('run', '--rm', '--label', label, '--memory', '512m', '--network', net, '--volumes-from', container, '--user', '33:33', ...env, CLI, 'wp', ...args);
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
  return {db, site, wp, docker, container};
}

// Tom signs in to WordPress. Its admin forbids framing, so the header is
// dropped on its way to the film's frame. Its files are fetched ahead: loading
// them inside a cut leaves silent seconds.
export async function openWordPress(d, site) {
  const request = d.page.context().request;
  const r = await request.post(`${site}/wp-login.php`, {form: {log: 'tom', pwd: 'film-only', testcookie: '1'}, headers: {Cookie: 'wordpress_test_cookie=WP%20Cookie%20check'}, maxRedirects: 0});
  if (r.status() !== 302) throw new Error(`take: Tom signs in to WordPress (${r.status()})`);
  const fetched = new Map(), get = async (url) => { const a = await request.get(url); if (a.ok()) fetched.set(url, {status: a.status(), headers: a.headers(), body: await a.body()}); };
  const html = await (await request.get(`${site}/wp-admin/edit.php`)).text();
  const files = [...html.matchAll(/(?:src|href)=['"]([^'"]+\.(?:js|css)[^'"]*|[^'"]*load-(?:scripts|styles)\.php[^'"]*)['"]/g)].map((m) => new URL(m[1].replace(/&(?:#038|amp);/g, '&'), `${site}/wp-admin/`).href);
  await Promise.all([...new Set(files)].filter((u) => u.startsWith(site)).map(get));
  console.log(`  ${fetched.size} files of the posts list are ready`);
  await d.page.route(`${site}/**`, async (route) => {
    const url = route.request().url(), ready = fetched.get(url);
    if (ready) return route.fulfill(ready);
    if (!url.startsWith(`${site}/wp-admin/`)) return route.continue();
    const answer = await route.fetch(), headers = {...answer.headers()};
    delete headers['x-frame-options']; delete headers['content-security-policy'];
    await route.fulfill({response: answer, headers});
  });
}
