// Upstream for the wordpress film: a real WordPress (the official image, its
// own installer, posts written with WP-CLI) on the shared MySQL test container,
// and the repository's host on the same database with one rule list.
//   rest      {path}: a request to WordPress's own REST API, as it answers
//   graphql   {query}: a request to BifrostQL
//   anonymous the same request without the sign-in: the status it gets
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream, signedIn} from '../../stage/stage.mjs';
import {consolePage, sourcePage} from '../../stage/console-page.mjs';
import {startWordPress} from '../../stage/wordpress.mjs';
import {trailsPage} from './trails-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORT = Number(process.env.PORT || 5401);
// Closed, except for reading the three tables the trail finder needs.
export const RULES = [
  ':root { policy-default: deny }',
  '*.wp_posts { policy-actions: read; policy-read-deny: post_password }',
  '*.wp_postmeta { policy-actions: read }',
  '*.wp_users { policy-actions: read; policy-read-deny: user_email }',
];

await runUpstream('wordpress', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  stage.build({projects: ['src/BifrostQL.Host']});
  const {db, site} = await startWordPress(stage, {name: 'wordpress', port: PORT + 2});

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
