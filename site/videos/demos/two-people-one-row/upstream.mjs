// Upstream for two-people-one-row: the engine spawns this, waits for the frame
// page on PORT, records, then SIGTERMs it. The quickstart's Shop database with
// a version column on orders. The host starts without a rule; the take's
// `guard` action adds it and restarts the host, as an operator does after
// editing appsettings.json.
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream} from '../../stage/stage.mjs';
import {signedInStage} from '../../stage/signed-in.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5471), host: 5473};

await runUpstream('two-people-one-row', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  const {restart} = await signedInStage(stage, {
    name: 'Shop', port: PORTS.host,
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'version.sql')],
    metadata: [],
    people: {dana: {role: 'clerk'}, sam: {role: 'clerk'}},
  });
  // The host's own file as it is before the rule, kept for the take to show.
  const before = await stage.routes['/settings']();
  stage.routes['/settings-before'] = async () => before;
  stage.actions.guard = async () => { await restart(['dbo.orders { concurrency-token: version }']); return {ok: true}; };
  stage.serveFrame(PORTS.frame, {main: '/sql', title: 'Shop'});
});
