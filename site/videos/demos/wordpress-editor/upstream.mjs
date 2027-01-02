// Upstream for the wordpress-editor film: the desktop app on the database of a
// real WordPress, with one photo attached to one post.
//   sql-rows {sql}: a SELECT, run by MySQL's own client; {columns, rows}
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream} from '../../stage/stage.mjs';
import {consolePage} from '../../stage/console-page.mjs';
import {startWordPress} from '../../stage/wordpress.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORT = Number(process.env.PORT || 5431);

await runUpstream('wordpress-editor', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  stage.build({projects: ['src/BifrostQL.UI'], spa: true});
  const {db, site, wp, docker, container} = await startWordPress(stage, {name: 'wordpress-editor', port: PORT + 2});
  // A photo in the media library, as WordPress stores it: a file, a post of type attachment and two meta rows.
  const file = '/var/www/html/wp-content/alder-ridge.jpg';
  docker('cp', path.join(here, 'alder-ridge.jpg'), `${container}:${file}`);
  docker('exec', container, 'chown', 'www-data', file);
  const ridge = wp('post', 'list', '--post_type=post', '--title=Alder Ridge at sunrise', '--field=ID');
  wp('media', 'import', file, `--post_id=${ridge}`, '--title=Alder Ridge, first light', '--user=tom', '--featured_image');

  const ui = await stage.startUi('ui', {db, port: PORT + 1, connect: true});
  stage.state.site = site; stage.state.ui = ui.url;
  stage.actions['sql-rows'] = async ({sql}) => {
    const columns = [...sql.match(/^SELECT\s+([\s\S]+?)\s+FROM\s/i)[1].matchAll(/(?:[^,(]|\([^)]*\))+/g)].map(([c]) => c.trim().split(/\s+AS\s+/i).pop());
    const rows = db.sql(`${sql}\n`).split('\n').filter((l) => l.trim()).map((l) => l.split('\t'));
    return {columns, rows: rows.map((r) => Object.fromEntries(columns.map((c, i) => [c, r[i]])))};
  };
  stage.routes['/sql'] = async () => ({body: consolePage({title: 'MySQL'})});
  stage.serveFrame(PORT, {main: '/sql', title: 'Ridge & River'});
});
