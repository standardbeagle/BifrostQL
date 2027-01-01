// The trail finder: a page outside WordPress that reads the posts through
// BifrostQL, one request, and draws a card for each.
export const QUERY = `{
  wp_posts(
    filter: {post_status: {_eq: "publish"}, post_type: {_eq: "post"}}
    sort: [post_date_desc, iD_asc]
  ) {
    data { post_title wp_users { display_name } _meta }
  }
}`;
export const trailsPage = () => `<!DOCTYPE html><html><head><meta charset="utf-8"><title>Trail finder</title><style>
  *{box-sizing:border-box}body{margin:0;height:100vh;overflow:hidden;background:#f1f5ee;color:#1d2a20;font:24px/1.4 Inter,'Segoe UI',system-ui,sans-serif}
  header{padding:16px 36px;background:#23483a;color:#fff;font-weight:800;font-size:34px}
  ul{list-style:none;margin:0;padding:18px 36px;display:grid;gap:12px}
  li{display:grid;grid-template-columns:1fr 150px 190px;align-items:center;background:#fff;border-radius:16px;padding:12px 28px;box-shadow:0 1px 5px #0002}
  strong{display:block;font-size:32px}small{font-size:22px;color:#5c6b60}b{font-size:38px;color:#23483a}
  em{justify-self:end;font-style:normal;font-weight:800;border-radius:999px;padding:8px 24px;background:#dff0d8;color:#2b5d1e}em.moderate{background:#fff0cc;color:#7d5300}em.hard{background:#fbdcd6;color:#98291a}
</style></head><body><header>Trail finder</header><ul></ul><script>
  window.load = async () => {
    const r = await fetch('/__stage/graphql', {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({query: ${JSON.stringify(QUERY)}})});
    window.last = await r.json();
    if (window.last.errors) return;
    const el = (tag, text, cls) => { const e = document.createElement(tag); e.textContent = text; if (cls) e.className = cls; return e; };
    document.querySelector('ul').replaceChildren(...window.last.data.wp_posts.data.map((p) => { const li = document.createElement('li'), who = document.createElement('div');
      who.append(el('strong', p.post_title), el('small', 'by ' + p.wp_users.display_name));
      li.append(who, el('b', p._meta.trail_km + ' km'), el('em', p._meta.trail_difficulty, p._meta.trail_difficulty)); return li; }));
  };
</script></body></html>`;
