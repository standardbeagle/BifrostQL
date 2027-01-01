// wordpress: one continuous take on a real WordPress and the trail finder next
// to it. The take stops when a claim does not hold.
//
//   1. The blog, and what its REST API says about a post.
//   2. BifrostQL on the same database: the settings.
//   3. One request: titles, authors and the custom fields.
//   4. The trail finder filled from it; Tom publishes in WordPress, and the post shows up.
//   5. What stays closed: a write, and anyone without a sign-in.
import {onPage, showMain} from '../../../stage/take.mjs';
import {spoken} from '../../../stage/spoken.mjs';
import {QUERY} from '../trails-page.mjs';

const REST = '/wp/v2/posts';
const WRITE = 'mutation {\n  wp_posts(update: {iD: 4, post_title: "Changed"})\n}';
const DRAFTS = '{\n  wp_posts(filter: {post_status: {_eq: "draft"}}) {\n    data { post_title post_status }\n  }\n}';

export default async function run(d) {
  const {stage, line, cut, must} = spoken(d, import.meta.url);
  const cf = () => d.cf();
  const site = (await stage.state()).site;
  const show = (url, ready) => showMain(d, url, ready, {cover: false});
  const ours = (path, ready) => show(`${stage.base}${path}`, ready);
  const ask = async (path, title, endpoint, action, request) => {
    await ours(path, () => typeof window.consoleSet === 'function');
    await cf().evaluate((c) => window.consoleSet(c), {title, endpoint, action, request});
  };
  const press = async () => {
    const before = await cf().evaluate(() => window.consoleRuns);
    await d.click(cf().getByRole('button', {name: /^Run/}), {after: 100});
    await cf().waitForFunction((n) => window.consoleRuns === n + 1, before);
    await d.hideCursor();
    return cf().evaluate(() => window.consoleLast);
  };
  const close = (ms = 1000) => d.frame([onPage(d, {x: 0, y: 0, width: 1000, height: 562})], {pad: 0, ms});
  // The blog at a browser zoom that fits three posts on the screen.
  const blog = async (url, text) => {
    await show(url, new Function(`return document.body.innerText.includes(${JSON.stringify(text)})`));
    await cf().evaluate(() => { document.body.style.zoom = 0.6; });
  };
  // Tom's own posts list. WordPress forbids framing it, so the header is dropped on its way to the film's frame.
  const signInTom = async () => {
    const r = await d.page.context().request.post(`${site}/wp-login.php`, {form: {log: 'tom', pwd: 'film-only', testcookie: '1'}, headers: {Cookie: 'wordpress_test_cookie=WP%20Cookie%20check'}, maxRedirects: 0});
    must(r.status() === 302, `Tom signs in to WordPress (${r.status()})`);
    // Its page and files are fetched while the voice speaks: loading them inside the cut left five silent seconds.
    const fetched = new Map(), get = async (url) => { const a = await d.page.context().request.get(url); if (a.ok()) fetched.set(url, {status: a.status(), headers: a.headers(), body: await a.body()}); return a; };
    const html = await (await d.page.context().request.get(`${site}/wp-admin/edit.php`)).text();
    const files = [...html.matchAll(/(?:src|href)=['"]([^'"]+\.(?:js|css)[^'"]*|[^'"]*load-(?:scripts|styles)\.php[^'"]*)['"]/g)].map((m) => new URL(m[1].replaceAll('&#038;', '&').replaceAll('&amp;', '&'), `${site}/wp-admin/`).href);
    await Promise.all([...new Set(files)].filter((u) => u.startsWith(site)).map(get));
    console.log(`  ${fetched.size} files of the posts list are ready`);
    await d.page.route(`${site}/**`, async (route) => {
      const url = route.request().url(), ready = fetched.get(url);
      if (ready) return route.fulfill(ready);
      if (!url.startsWith(`${site}/wp-admin/`)) return route.continue();
      const answer = await route.fetch(), headers = {...answer.headers()};
      delete headers['x-frame-options']; delete headers['content-security-policy'];
      await route.fulfill({response: answer, headers});
    });
  };
  const finder = async () => {
    await ours('/trails', () => typeof window.load === 'function');
    await cf().evaluate(() => window.load());
    const a = await cf().evaluate(() => window.last);
    must(!a.errors, `the trail finder gets its posts (${JSON.stringify(a).slice(0, 300)})`);
    return a.data.wp_posts.data;
  };

  // --- What the film claims, measured before it is said ------------------------------------
  const rest = await stage.act('rest', {query: REST});
  must(rest.length === 3 && rest.every((p) => p.author === 1 && !JSON.stringify(p).includes('trail_km')), `WordPress's own API: three posts, the author as a number, no trail length (${JSON.stringify(rest[0]).slice(0, 300)})`);
  must((await stage.act('anonymous', {query: QUERY})).status === 401, 'nobody gets in without signing in');
  const options = await stage.act('graphql', {query: '{ wp_options { data { option_name } } }'});
  must(JSON.stringify(options).includes('Access denied by authorization policy'), `the settings table is closed (${JSON.stringify(options)})`);

  const secret = await stage.act('graphql', {query: '{ wp_posts { data { post_password } } }'});
  must(!secret.data?.wp_posts && /not permitted by authorization policy/.test(JSON.stringify(secret)), `post passwords are closed (${JSON.stringify(secret)})`);

  const hidden = await stage.act('graphql', {query: '{ wp_users { data { user_pass } } }'});
  must(JSON.stringify(hidden).includes("Cannot query field 'user_pass'"), `no password field (${JSON.stringify(hidden)})`);
  const drafts = await stage.act('graphql', {query: DRAFTS}); // why the finder asks for published posts
  must(drafts.data?.wp_posts.data.length === 2, `a signed-in caller reads drafts (${JSON.stringify(drafts)})`);

  // --- 1. The blog, and its own API ------------------------------------------------------------
  await blog(`${site}/`, 'Alder Ridge at sunrise');
  await d.stage();
  await d.hideCursor();
  const column = await cf().evaluate(() => { const r = [...document.querySelectorAll('h2, h3')].find((h) => h.textContent.includes('Alder Ridge')).getBoundingClientRect(); return {x: r.left, y: r.top}; });
  const opening = d.push(onPage(d, {x: column.x - 60, y: Math.max(0, column.y - 40), width: 680, height: 382}), {from: {x: 0, y: 0, width: 1920, height: 1080}, pad: 0, ms: 5600});
  await d.sleep(450);
  d.mark('open');
  const n1 = line('n1');
  await opening;
  await n1.done;
  await cut(() => ask('/rest', 'WordPress REST API', REST, 'rest', `${REST}?_fields=title,author,meta`));
  const n2 = line('n2');
  await d.sleep(500);
  const own = await press();
  must(own.length === 3 && !JSON.stringify(own).includes('trail_km'), `no trail length in WordPress's answer (${JSON.stringify(own).slice(0, 300)})`);
  await close();
  await n2.done;

  // --- 2. The settings -------------------------------------------------------------------------
  const mark = (i) => cf().evaluate((k) => window.mark(k), i);
  await cut(() => ours('/settings', () => !!document.querySelector('[data-mark="2"]')));
  const n3 = line('n3');
  await n3.at('the same database');
  await mark(0);
  await n3.done;
  const n4 = line('n4');
  await mark(1);
  await n4.at('open');
  await cf().evaluate(() => document.querySelectorAll('.l').forEach((l) => l.classList.toggle('on', ['2', '3', '4'].includes(l.dataset.mark))));
  await n4.done;

  // --- 3. One request --------------------------------------------------------------------------
  await cut(() => ask('/console', 'GraphQL', 'BifrostQL · /graphql', 'graphql', QUERY));
  const n5 = line('n5');
  await d.sleep(300);
  const answer = await press();
  const posts = answer.data?.wp_posts.data;
  must(posts?.length === 3 && posts.every((p) => p.wp_users.display_name === 'Tom Okafor') && posts.map((p) => `${p._meta.trail_km} ${p._meta.trail_difficulty}`).join() === '8.5 hard,11 moderate,5 easy', `three posts with author and fields (${JSON.stringify(answer).slice(0, 400)})`);
  console.log(`answer: ${JSON.stringify(answer)}`); // the page shows this answer
  // The first post whole: title, author, length and difficulty. The answer is longer than its pane, so it scrolls up first.
  const shown = await cf().evaluate(async () => {
    const res = document.getElementById('res'), walk = document.createTreeWalker(res, NodeFilter.SHOW_TEXT), at = {};
    for (let n = walk.nextNode(); n; n = walk.nextNode()) for (const word of ['post_title', 'trail_difficulty', 'trail_km']) {
      const i = n.data.indexOf(word);
      if (i < 0 || at[word]) continue;
      at[word] = document.createRange(); at[word].setStart(n, i); at[word].setEnd(n, i + 4);
    }
    const y = (word) => at[word].getBoundingClientRect().top;
    res.scrollTo({top: res.scrollTop + y('post_title') - res.getBoundingClientRect().top - 24, behavior: 'smooth'});
    await new Promise((r) => setTimeout(r, 700));
    return {top: y('post_title') - 24, last: Math.max(y('trail_difficulty'), y('trail_km'))};
  });
  must(shown.last - shown.top < 380, `length and difficulty are in the picture (${JSON.stringify(shown)})`);
  await d.frame([onPage(d, {x: 0, y: shown.top, width: 780, height: 438})], {pad: 0, ms: 1000});
  await n5.done;
  await d.hold('the answer', 900);

  // --- 4. The trail finder ------------------------------------------------------------------------
  await cut(async () => { must((await finder()).length === 3, 'three cards'); });
  const n6 = line('n6');
  const signedIn = signInTom();
  signedIn.catch(() => {}); // awaited below
  await n6.done;
  await signedIn;
  await cut(async () => {
    await show(`${site}/wp-admin/edit.php`, () => document.querySelectorAll('#the-list tr.type-post').length === 5);
    // Off camera: Playwright's mouse misses in the scaled stage, and a click before WordPress's own script is ready does nothing.
    await cf().waitForFunction(() => {
      if (document.querySelector('#the-list .inline-edit-row')) return true;
      [...document.querySelectorAll('#the-list tr.type-post')].find((t) => t.textContent.includes('Autumn route')).querySelector('button.editinline').click();
      return false;
    }, null, {polling: 250, timeout: 15000});
    await cf().locator('#the-list .inline-edit-row select[name="_status"] option[value="publish"]').waitFor({state: 'attached', timeout: 5000});
  });
  const n7 = line('n7');
  await d.sleep(500);
  await cf().locator('#the-list .inline-edit-row select[name="_status"]').selectOption('publish');
  await d.click(cf().locator('#the-list .inline-edit-row button.save'), {after: 100});
  await cf().waitForFunction(() => { const row = [...document.querySelectorAll('#the-list tr.type-post')].find((t) => t.textContent.includes('Autumn route') && !t.matches('.inline-edit-row')); return row && !row.querySelector('.post-state') && !document.querySelector('#the-list .inline-edit-row'); });
  await d.hideCursor();
  await n7.at('The trail finder', 500);
  await cut(async () => { must((await finder()).some((p) => p.post_title.startsWith('Autumn route')), 'the new post is in the trail finder'); });
  await n7.done;

  // --- 5. What stays closed -----------------------------------------------------------------------
  await cut(() => ask('/console', 'GraphQL', 'BifrostQL · /graphql', 'graphql', WRITE));
  const n8 = line('n8'); // the request runs while the voice names it, and the refusal is there for "is denied"
  const refused = await press();
  must(JSON.stringify(refused).includes('Access denied by authorization policy'), `the write is refused (${JSON.stringify(refused)})`);
  await close();
  await n8.done;
  await cut(() => ask('/console', 'GraphQL', 'BifrostQL · /graphql · no sign-in', 'anonymous', QUERY));
  const n9 = line('n9');
  const refusedAll = await press();
  must(refusedAll.status === 401, `without a sign-in there is no answer (${JSON.stringify(refusedAll)})`);
  await close();
  await n9.done;
  await cut(finder);
  await d.hold('payoff: the trail finder', 1100);
  d.mark('tagline');
}
