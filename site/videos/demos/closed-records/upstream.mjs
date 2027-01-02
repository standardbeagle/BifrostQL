// Upstream for closed-records: the engine spawns this, waits for the frame page
// on PORT, records, then SIGTERMs it. The quickstart's Shop database, first with
// no rules at all, then with two: a closed order takes no changes, and no new lines.
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream} from '../../stage/stage.mjs';
import {signedInStage} from '../../stage/signed-in.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5451), host: 5453};

const RULES = [
  "dbo.orders { policy-write-when: status <> 'closed'; policy-write-when-code: order_closed }",
  "dbo.order_items.order_id { fk-requires: status <> 'closed'; fk-requires-code: order_closed }",
];

await runUpstream('closed-records', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  const {db, restart} = await signedInStage(stage, {
    name: 'Shop', port: PORTS.host, schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql')],
    metadata: [],
    people: {priya: {role: 'accounts'}, sam: {role: 'sales'}, ana: {role: 'admin'}},
  });
  // Order 1 goes back to how it was, and the host restarts on the two rules.
  stage.actions['add-rules'] = async () => {
    db.sql("UPDATE orders SET region = 'west', status = 'open' WHERE id = 1;\nGO\n");
    await restart(RULES);
    return {rules: RULES.length};
  };
  stage.serveFrame(PORTS.frame, {main: '/sql', title: 'Shop'});
});
