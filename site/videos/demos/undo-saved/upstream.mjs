// Upstream for undo-saved: the engine spawns this, waits for the frame page on
// PORT, records, then SIGTERMs it. The Shop database of the quickstart film
// plus a version on orders and the undo and history tables, and one rule on orders.
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream} from '../../stage/stage.mjs';
import {signedInStage} from '../../stage/signed-in.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5411), host: 5413};
const RULE = 'dbo.orders { deferrable: enabled; undo-window: 90d; concurrency-token: version; history: enabled }';

await runUpstream('undo-saved', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  await signedInStage(stage, {
    name: 'Shop', port: PORTS.host,
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'undo.sql')],
    metadata: [':root { history-table: dbo.__history }', RULE], mark: [RULE],
    people: {sam: {role: 'clerk'}, dana: {role: 'manager'}},
  });
  stage.serveFrame(PORTS.frame, {main: '/sql', title: 'Shop'});
});
