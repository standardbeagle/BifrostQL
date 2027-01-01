// The stage of a film that shows only the desktop app on one database:
//
//   import {desktopFilm} from '../../stage/desktop-film.mjs';
//   await desktopFilm(import.meta.url, {port: 5391, schema: ['../quickstart/db/shop.sql'], open: '/orders'});
//
// Off camera it builds the desktop UI, creates the Shop database from the
// schema files (paths from the demo's folder) and starts `bifrostui
// --headless` on the frame's port + 1, with its bridge on loopback HTTP.
// `open` is the app path the film starts on. The take's half is
// desktop-take.mjs. Action: sql-rows (a SELECT, for the take's checks).
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream} from './stage.mjs';

export async function desktopFilm(demoUrl, {port, schema, open = '/', metadata = []}) {
  const demo = path.dirname(fileURLToPath(demoUrl));
  await runUpstream(path.basename(demo), path.join(demo, 'out', '.work', 'stage'), async (stage) => {
    stage.build({projects: ['src/BifrostQL.UI'], spa: true});
    const db = stage.database('sqlserver', 'shop', {name: 'Shop', schema: schema.map((f) => path.resolve(demo, f))});
    fs.rmSync(path.dirname(stage.vaultPath('ui')), {recursive: true, force: true});
    const ui = await stage.startUi('ui', {db, port: port + 1, connect: true, httpBridge: true, metadata});
    stage.state.db = {name: db.name, ui: ui.url};
    stage.actions['sql-rows'] = async ({sql}) => {
      const out = db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`);
      return {rows: out.split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim()).map((l) => l.split('\t').map((v) => v.trim()))};
    };
    stage.routes['/blank'] = async () => ({body: '<!doctype html><title>Shop</title>'});
    stage.serveFrame(port, {main: '/blank', side: `${ui.url}${open}`, title: 'Shop', solo: true});
  });
}
