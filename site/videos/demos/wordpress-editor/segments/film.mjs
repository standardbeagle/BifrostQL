// wordpress-editor: one continuous take on the database of a real WordPress.
// The take stops when a claim does not hold.
//
//   1. The raw tables: everything in wp_posts, custom fields that name a post by number.
//   2. The same database in the desktop app: readable names, the author, the post of a field.
//   3. From a post to its picture.
//   4. A draft's title, changed here and read in WordPress.
import {onPage, showMain} from '../../../stage/take.mjs';
import {spoken} from '../../../stage/spoken.mjs';
import {openWordPress} from '../../../stage/wordpress.mjs';

const POSTS = 'SELECT ID, post_author, post_parent, post_type, post_title, post_status\nFROM wp_posts';
const META = "SELECT post_id, meta_key, meta_value\nFROM wp_postmeta\nWHERE meta_key LIKE 'trail%'";
const LINKS = "SELECT COUNT(*) AS foreign_keys\nFROM information_schema.referential_constraints\nWHERE constraint_schema = DATABASE()";
const HIDDEN = ['post_date', 'post_date_gmt', 'post_content', 'post_excerpt', 'comment_status', 'ping_status', 'post_password', 'post_name', 'to_ping', 'pinged',
  'post_modified', 'post_modified_gmt', 'post_content_filtered', 'menu_order', 'post_mime_type', 'comment_count'];
const ALL_BUT_TITLE = ['ID', 'post_author', 'post_status', 'post_parent', 'guid', 'post_type', ...HIDDEN].join(', ');
const TITLE = 'Autumn route, 9 km';

export default async function run(d) {
  const {stage, line, cut, must} = spoken(d, import.meta.url);
  const {site, ui} = await stage.state();
  const cf = () => d.cf();
  const sql = async (query) => (await stage.act('sql-rows', {sql: query})).rows;
  const ask = (request, hero) => cf().evaluate((c) => window.consoleSet(c), {title: 'MySQL', endpoint: "the blog's own database", action: 'sql-rows', request, hero});
  const press = async () => {
    const before = await cf().evaluate(() => window.consoleRuns);
    await d.click(cf().getByRole('button', {name: /^Run/}), {after: 100});
    await cf().waitForFunction((n) => window.consoleRuns === n + 1, before);
    await d.hideCursor();
    return (await cf().evaluate(() => window.consoleLast)).rows;
  };
  const whole = (ms = 700) => d.unfocus({ms});
  const row = (title) => cf().locator('tbody tr', {hasText: title}).first();
  const entry = (name) => cf().getByRole('link').filter({has: cf().getByText(name, {exact: true})}).first();
  const heading = (name) => cf().locator('thead th').filter({hasText: name}).first();
  const see = async (locator, what) => { await locator.waitFor({timeout: 15000}).catch(() => must(false, what)); return locator; };
  // The grid glides sideways to a column, as a hand on the scroll bar would.
  const glideTo = async (locator) => {
    await locator.evaluate((e) => e.scrollIntoView({behavior: 'smooth', inline: 'center', block: 'nearest'}));
    await d.sleep(900);
  };

  // --- 1. The raw tables --------------------------------------------------------------------
  await openWordPress(d, site); // before the film: signing in later leaves silent seconds
  // Off camera: the app in the light theme (it remembers), then back to the SQL client.
  await showMain(d, `${ui}/`, () => document.body.innerText.includes('Post Meta'), {cover: false});
  await cf().getByRole('radio', {name: 'Light'}).evaluate((b) => b.click());
  // Posts has 23 columns: these are switched off as its Columns menu does it, so a title and a picture fit the screen.
  await cf().evaluate((hidden) => localStorage.setItem('bifrost-col-visibility:wp_posts', JSON.stringify(Object.fromEntries(hidden.map((c) => [c, false])))), HIDDEN);
  // and its title column is drawn wider, as a hand on its edge would.
  await cf().evaluate(() => localStorage.setItem('bifrost-col-sizes:wp_posts', JSON.stringify({post_title: 260})));
  await showMain(d, `${stage.base}/sql`, () => typeof window.consoleSet === 'function', {cover: false});
  await ask(POSTS);
  await cf().evaluate(() => document.getElementById('run').click());
  await cf().waitForFunction(() => window.consoleRuns >= 1);
  const raw = (await cf().evaluate(() => window.consoleLast)).rows;
  must(raw.length === 6 && raw.every((r) => /^\d+$/.test(r.post_author)) && raw.filter((r) => r.post_status === 'draft').length === 2 && raw.find((r) => r.post_type === 'attachment')?.post_parent === raw.find((r) => r.post_title === 'Alder Ridge at sunrise').ID,
    `posts, two drafts and a picture in one table, authors as numbers (${JSON.stringify(raw)})`);
  await d.stage();
  await d.hideCursor();
  const cell = (text) => cf().locator('#res td', {hasText: text}).first();
  const opening = d.push({x: 0, y: 0, width: 1920, height: 1080}, {from: onPage(d, {x: 0, y: 60, width: 760, height: 428}), pad: 0, ms: 4600});
  await d.sleep(450);
  d.mark('open');
  const n1 = line('n1');
  await opening;
  await n1.at('mixes');
  await d.frame([cell('Alder Ridge at sunrise'), cell('Autumn route'), cell('attachment')], {pad: 70, ms: 800, max: 1.6});
  await n1.done;
  const n2 = line('n2');
  await n2.at('custom fields');
  await cut(() => ask(META));
  const fields = await press();
  const draft = raw.find((r) => r.post_title === 'Autumn route').ID;
  must(fields.some((r) => r.post_id === draft && r.meta_key === 'trail_km' && r.meta_value === '9'), `the length names the draft by number (${JSON.stringify(fields)})`);
  await n2.at('No foreign keys', 900);
  await cut(() => ask(LINKS, {column: 'foreign_keys', label: 'foreign keys', bad: true}));
  const links = await press();
  must(links[0].foreign_keys === '0', `no foreign keys (${JSON.stringify(links)})`);
  await n2.done;

  // --- 2. The same database in the app --------------------------------------------------------
  await cut(() => showMain(d, `${ui}/`, () => document.body.innerText.includes('Post Meta'), {cover: false}));
  const n3 = line('n3');
  for (const name of ['Posts', 'Post Meta', 'Comments', 'Users']) await see(entry(name), `the list shows ${name}`);
  await n3.at('adds the links', 700);
  await d.frame([entry('Comment Meta'), entry('Users')], {pad: 40, ms: 900, max: 1.7});
  await n3.done;
  await whole(500);
  const n4 = line('n4');
  await d.click(entry('Posts'), {after: 300});
  await see(row('Autumn route').getByText('Tom Okafor'), 'the draft shows its author by name');
  await d.hideCursor();
  await n4.at('author column');
  await d.frame([heading('Post Author'), heading('Post Status'), row('Autumn route').getByText('Tom Okafor')], {pad: 90, ms: 800, max: 1.5});
  await n4.done;
  await whole(500);
  const n5 = line('n5');
  await d.click(entry('Post Meta'), {after: 300});
  const length = cf().locator('tbody tr', {hasText: 'trail_km'}).filter({hasText: 'Autumn route'}).first();
  await see(cf().locator('tbody tr', {hasText: 'trail_km'}).first(), 'Post Meta lists the lengths');
  await n5.at('each length', 500);
  await d.click(cf().getByRole('button', {name: /next page/i}), {after: 300}); // the draft is the last post, on page 2
  await see(length.getByText('9', {exact: true}), 'nine kilometers stands beside the title of the draft');
  await d.hideCursor();
  await n5.at('Nine kilometers');
  await d.frame([length.getByText('Autumn route'), length.getByText('9', {exact: true})], {pad: 90, ms: 800, max: 1.7});
  await n5.done;

  // --- 3. From a post to its picture ------------------------------------------------------------
  const fetched = [];
  d.page.on('request', (r) => { if (r.url().includes('/wp-content/uploads/')) fetched.push(r.url()); });
  await whole(500);
  const n6 = line('n6');
  await d.click(entry('Posts'), {after: 300});
  const children = row('Alder Ridge at sunrise').locator('a[href*="/wp_posts/from/"]').first();
  await see(children, 'the post links to the entries that belong to it');
  await glideTo(children);
  await n6.at('stored as');
  await d.click(children, {after: 300});
  await d.page.mouse.move(2, 760); // off the headings, whose cards open under a resting pointer
  const show = cf().getByRole('button', {name: /^Show picture/}).first();
  await see(show, 'the entry holds a picture');
  must(await cf().locator('tbody tr').count() === 1, 'the post has one entry');
  await d.hideCursor();
  await n6.at("There's one", 900);
  await glideTo(show);
  await n6.done;
  must(fetched.length === 0, `no picture is fetched before the click (${fetched})`);
  const n7 = line('n7');
  await d.click(show, {after: 200});
  const picture = cf().locator('img[alt$=".jpg"]').first();
  await see(picture, 'the picture opens');
  await cf().waitForFunction(() => [...document.images].some((i) => i.alt.endsWith('.jpg') && i.naturalWidth === 1600), null, {timeout: 15000});
  await d.hideCursor();
  must(fetched.length >= 1, 'the picture came from the blog');
  await d.frame([picture], {pad: 90, ms: 900, max: 1.8});
  await n7.done;

  // --- 4. A draft's title ---------------------------------------------------------------------------
  const id = (await sql("SELECT ID FROM wp_posts WHERE post_title = 'Autumn route'"))[0].ID;
  const others = async () => JSON.stringify(await sql(`SELECT ${ALL_BUT_TITLE} FROM wp_posts WHERE ID = ${id}`));
  const before = await others();
  await cut(async () => {
    await d.page.keyboard.press('Escape');
    await whole(0);
    await showMain(d, `${ui}/wp_posts`, () => document.body.innerText.includes('Autumn route'), {cover: false});
    await d.page.mouse.move(2, 2); // or the buttons of the row under the last click show on another row
  });
  const n8 = line('n8');
  const title = row('Autumn route').getByText('Autumn route', {exact: true});
  const at = await d.box(title);
  await d.moveTo(at.x + 30, at.y + at.height / 2, {ms: 500});
  await d.click(cf().getByRole('button', {name: 'Edit row'}), {after: 200});
  const form = cf().getByRole('dialog'), field = form.getByLabel(/post title/i).first();
  await see(field, 'the draft opens in a form');
  await n8.at('changes the title');
  await d.click(field, {after: 100});
  await field.evaluate((e) => e.setSelectionRange(e.value.length, e.value.length));
  await d.page.keyboard.type(TITLE.slice('Autumn route'.length), {delay: 90});
  await n8.at('saves');
  await d.click(form.getByRole('button', {name: /^Save/}), {after: 100});
  await form.waitFor({state: 'hidden', timeout: 15000}).catch(() => must(false, 'the draft saves'));
  await see(row(TITLE), 'the table shows the new title');
  await d.hideCursor();
  const renamed = row(TITLE).getByText(TITLE, {exact: true});
  await glideTo(renamed);
  await d.frame([heading('Post Title'), renamed], {pad: 160, ms: 800, max: 1.5});
  const after = await others();
  must(after === before, `every other column is as it was (${before} ${after})`);
  await n8.done;
  await cut(() => showMain(d, `${site}/wp-admin/edit.php`, () => document.querySelectorAll('#the-list tr.type-post').length === 5, {cover: false}));
  const n9 = line('n9');
  const listed = cf().locator('#the-list tr.type-post', {hasText: TITLE}).first();
  await see(listed, 'WordPress lists the new title');
  await d.frame([listed], {pad: 160, ms: 900, max: 1.5});
  await n9.done;
  await d.hold('the new title in WordPress', 900);
  d.mark('tagline');
}
