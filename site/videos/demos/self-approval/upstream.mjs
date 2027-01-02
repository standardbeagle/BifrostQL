// Upstream for self-approval: the engine spawns this, waits for the frame page
// on PORT, records, then SIGTERMs it. The Shop database of the quickstart film
// plus the approval queue, and one rule on products.
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream} from '../../stage/stage.mjs';
import {signedInStage} from '../../stage/signed-in.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5401), host: 5403};

await runUpstream('self-approval', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  await signedInStage(stage, {
    name: 'Shop', port: PORTS.host,
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'pending-changes.sql')],
    metadata: ['dbo.products { approval: enabled; approver-role: manager; self-approve: false }'],
    people: {dana: {role: 'manager'}, priya: {role: 'manager'}}, size: 22, // the rule on one line
  });
  stage.serveFrame(PORTS.frame, {main: '/sql', title: 'Shop'});
});
