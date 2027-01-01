// Upstream for server-says-no: the engine spawns this, waits for the frame page
// on PORT, records, then SIGTERMs it. The quickstart's Shop database. The host
// starts without rules; the take adds them.
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream} from '../../stage/stage.mjs';
import {signedInStage} from '../../stage/signed-in.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5461), host: 5463};
const RULES = ['dbo.customers.name { required: true; minlength: 2 }', 'dbo.customers.email { input-type: email }'];

await runUpstream('server-says-no', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  const {restart} = await signedInStage(stage, {
    name: 'Shop', port: PORTS.host, metadata: [],
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql')],
    people: {sam: {role: 'sales'}},
  });
  stage.actions['add-rules'] = async () => { await restart(RULES); return {rules: RULES.length}; };
  stage.serveFrame(PORTS.frame, {main: '/sql', title: 'Shop'});
});
