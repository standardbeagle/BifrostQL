// Upstream for save-order: the engine spawns this, waits for the frame page on
// PORT, records, then SIGTERMs it. The quickstart's Shop database with a check on
// quantities, and no metadata: the foreign key is all BifrostQL needs.
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream} from '../../stage/stage.mjs';
import {signedInStage} from '../../stage/signed-in.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5481), host: 5483};

await runUpstream('save-order', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  await signedInStage(stage, {
    name: 'Shop', port: PORTS.host, metadata: [],
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'order-desk.sql')],
    people: {dana: {role: 'sales'}},
  });
  stage.serveFrame(PORTS.frame, {main: '/sql', title: 'Shop'});
});
