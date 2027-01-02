// Upstream for invoice-state: the engine spawns this, waits for the frame page
// on PORT, records, then SIGTERMs it. A small Shop database with four invoices.
// The host starts without a rule; the take's `guard` action adds it and restarts
// the host, as an operator does after editing appsettings.json.
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream} from '../../stage/stage.mjs';
import {signedInStage} from '../../stage/signed-in.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5421), host: 5423};
const RULE = 'dbo.invoices { state-column: status; initial-state: draft; states: draft,sent,paid,void; '
  + 'transitions: draft->sent[sales,accounts]|sent->paid[accounts]|draft->void[accounts]|sent->void[accounts] }';

await runUpstream('invoice-state', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  const {restart} = await signedInStage(stage, {
    name: 'Shop', port: PORTS.host, schema: [path.join(here, 'db', 'invoices.sql')], metadata: [],
    people: {ana: {role: 'accounts'}, sam: {role: 'sales'}},
  });
  stage.actions.guard = async () => { await restart([RULE]); return {ok: true}; };
  stage.serveFrame(PORTS.frame, {main: '/sql', title: 'Shop'});
});
