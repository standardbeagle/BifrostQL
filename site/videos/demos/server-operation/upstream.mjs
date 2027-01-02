// Upstream for server-operation: the engine spawns this, waits for the frame
// page on PORT, records, then SIGTERMs it. The Shop database of the quickstart
// film with a stock count on products, and a host with one operation of its own.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {sourcePage} from '../../stage/console-page.mjs';
import {runUpstream} from '../../stage/stage.mjs';
import {signedInStage} from '../../stage/signed-in.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const HOST = 'site/videos/hosts/ServerOpsHost';
const CODE = path.join(here, '..', '..', 'hosts', 'ServerOpsHost', 'PlaceOrder.cs');
const PORTS = {frame: Number(process.env.PORT || 5431), host: 5433};
const MARKS = ['class PlaceOrder', 'InsertAsync("orders"', 'LockRowAsync', 'if (stock <', 'InsertAsync("order_items"', 'UpdateAsync("products"'];
const RULE = ':root { operations: placeOrder[clerk] }';

await runUpstream('server-operation', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  const {db} = await signedInStage(stage, {
    name: 'Shop', port: PORTS.host, project: HOST,
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'stock.sql')],
    metadata: [RULE], people: {kim: {role: 'clerk'}},
  });
  // The order the opening saved goes again, and the next one is number 6 once more.
  stage.actions['start-over'] = async () => {
    db.sql("DELETE FROM orders WHERE id = 6;\nDBCC CHECKIDENT('orders', RESEED, 5) WITH NO_INFOMSGS;\nGO\n");
    return {};
  };
  // The operation's own file, without the lines that only fill a dictionary or open a loop: every step fits on the page.
  stage.routes['/code'] = async () => {
    const text = fs.readFileSync(CODE, 'utf8'), all = text.split('\n');
    const line = (part) => {
      const n = all.findIndex((l) => l.includes(part)) + 1;
      if (!n) throw new Error(`PlaceOrder.cs has no line with ${part}`);
      return n;
    };
    const order = line('InsertAsync("orders"'), take = line('UpdateAsync("products"');
    const ranges = [[line('class PlaceOrder'), line('string Name')], [order, order], [line('foreach (var id'), line('LockRowAsync')], [line('QueryAsync("products"'), line('Not enough stock')], [line('InsertAsync("order_items"'), line('InsertAsync("order_items"')], [take, take], [line('= stock - line.Quantity'), line('= stock - line.Quantity')]];
    return {body: sourcePage('PlaceOrder.cs', 'the BifrostQL host', text, ranges, {size: 19, mark: MARKS})};
  };
  stage.serveFrame(PORTS.frame, {main: '/sql', title: 'Shop'});
});
