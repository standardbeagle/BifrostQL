import { test, expect, Page } from '@playwright/test';
import { runQuickstart, openTable, dataRows, gridSettled } from './helpers';

/**
 * Nothing in the editor may be cut off at the window's edge. jsdom has no layout,
 * so these measure a real browser: every control of the header, the grid toolbar
 * and the pagination footer lies inside the window, while the wide grid scrolls
 * inside its own scroller.
 *
 * Two different causes are pinned separately:
 *  - A narrow window (or real browser zoom, which shrinks the viewport): the
 *    header and grid toolbar were single non-wrapping flex rows, so their right
 *    ends ran past the edge. Fixed by wrapping them.
 *  - A CSS zoom on <html> (an embedding host, a recorder's UI zoom): the shell
 *    was sized 100vw x 100vh, which resolves against the unzoomed window and is
 *    then zoomed, so at zoom 1.5 the whole editor was 1.5x the window and its
 *    right and bottom edges were clipped. Fixed by sizing the shell 100%.
 *
 * Rects are compared with <html>'s own rect, which is the window in the same
 * coordinate space as every element's rect, zoomed or not.
 */
interface Box { name: string; left: number; right: number; top: number; bottom: number }

async function layout(page: Page) {
  return page.evaluate(() => {
    const box = (name: string, el: Element): Box => {
      const b = el.getBoundingClientRect();
      return { name, left: b.left, right: b.right, top: b.top, bottom: b.bottom };
    };
    const refresh = document.querySelector('button[aria-label="Refresh rows"]');
    const toolbar = refresh?.parentElement?.parentElement ?? null;
    const grid = document.querySelector('table:has(td[data-col-id])');
    let scroller: HTMLElement | null = grid?.parentElement ?? null;
    while (scroller && getComputedStyle(scroller).overflowX === 'visible') scroller = scroller.parentElement;
    const label = (el: Element) => (el.getAttribute('aria-label') || el.textContent || el.tagName).trim().slice(0, 40);
    const controls = [
      ...[...document.querySelectorAll('.bifrost-header button, .bifrost-header select')].map((el) => box(`header: ${label(el)}`, el)),
      ...(toolbar ? [...toolbar.querySelectorAll('button, [role="combobox"]')] : []).map((el) => box(`toolbar: ${label(el)}`, el)),
      ...['First page', 'Last page'].flatMap((name) => {
        const el = document.querySelector(`button[aria-label="${name}"]`);
        return el ? [box(`footer: ${name}`, el)] : [];
      }),
    ];
    const shell = document.querySelector('.app-container');
    return {
      window: box('window', document.documentElement),
      shell: shell ? box('shell', shell) : null,
      controls,
      toolbarFound: !!toolbar,
      gridScrolls: scroller ? scroller.scrollWidth > scroller.clientWidth + 1 : false,
    };
  });
}

function outside(boxes: Box[], frame: Box): string[] {
  return boxes
    .filter((b) => b.left < frame.left - 1 || b.right > frame.right + 1 || b.top < frame.top - 1 || b.bottom > frame.bottom + 1)
    .map((b) => `${b.name} [${Math.round(b.left)}..${Math.round(b.right)} x ${Math.round(b.top)}..${Math.round(b.bottom)}]`);
}

async function openWidePosts(page: Page) {
  await runQuickstart(page, 'Blog');
  await openTable(page, 'posts');
  await expect(dataRows(page).first()).toBeVisible({ timeout: 10_000 });
  await expect(page.getByRole('button', { name: 'Refresh rows' })).toBeVisible();
}

test.describe('Editor layout fits the window (Blog posts)', () => {
  test('a narrow window wraps the header and grid toolbar instead of clipping them', async ({ page }) => {
    await page.setViewportSize({ width: 853, height: 600 });
    await openWidePosts(page);
    const m = await layout(page);

    // Controls: the toolbar was found, all three control groups were measured,
    // and the grid really is wider than its pane (so this is the wide-table case).
    expect(m.toolbarFound).toBe(true);
    expect(m.controls.filter((c) => c.name.startsWith('header: ')).length).toBeGreaterThanOrEqual(9);
    expect(m.controls.filter((c) => c.name.startsWith('toolbar: ')).length).toBeGreaterThanOrEqual(4);
    expect(m.controls.filter((c) => c.name.startsWith('footer: '))).toHaveLength(2);
    expect(m.gridScrolls).toBe(true);

    expect(outside(m.controls, m.window)).toEqual([]);
  });

  test('a CSS zoom on <html> keeps the shell and its controls inside the window', async ({ page }) => {
    await page.setViewportSize({ width: 1280, height: 720 });
    await page.addInitScript(() => {
      const apply = () => { document.documentElement.style.zoom = '1.5'; };
      if (document.documentElement) apply();
      else document.addEventListener('readystatechange', apply, { once: true });
    });
    await openWidePosts(page);
    const m = await layout(page);

    expect(m.shell).not.toBeNull();
    expect(m.toolbarFound).toBe(true);
    expect(m.controls.filter((c) => c.name.startsWith('footer: '))).toHaveLength(2);
    expect(m.gridScrolls).toBe(true);

    expect(outside([m.shell!], m.window)).toEqual([]);
    expect(outside(m.controls, m.window)).toEqual([]);
  });

  test('a 1440px window keeps About and Disconnect on the brand row, above the pane switch', async ({ page }) => {
    // With nine pane buttons in the same row the header overflowed at 1440px and
    // wrapped Disconnect alone onto a second line under the logo.
    await page.setViewportSize({ width: 1440, height: 900 });
    await openWidePosts(page);
    const rows = await page.evaluate(() => {
      const mid = (el: Element | null) => {
        if (!el) return null;
        const b = el.getBoundingClientRect();
        return { top: b.top, bottom: b.bottom, center: (b.top + b.bottom) / 2 };
      };
      const button = (name: string) =>
        [...document.querySelectorAll('.bifrost-header button')].find((el) => el.textContent?.trim() === name) ?? null;
      const panes = document.querySelector('[role="group"][aria-label="Editor pane"]');
      return {
        logo: mid(document.querySelector('.bifrost-header__logo')),
        about: mid(button('About')),
        disconnect: mid(button('Disconnect')),
        panes: mid(panes),
        paneButtons: panes?.querySelectorAll('button').length ?? 0,
      };
    });

    // Control: the pane switch is the full twelve-button row (the bridge is on).
    expect(rows.paneButtons).toBe(12);
    expect(rows.logo).not.toBeNull();
    expect(Math.abs(rows.disconnect!.center - rows.logo!.center)).toBeLessThan(8);
    expect(Math.abs(rows.about!.center - rows.logo!.center)).toBeLessThan(8);
    expect(rows.panes!.top).toBeGreaterThanOrEqual(rows.disconnect!.bottom - 1);
  });

  // H-51: at about 800 px the Data pane's own table tools ran past the pane.
  // The 853 px test above measures the shell header and the grid toolbar
  // against the window; this one measures the table tools (the editor's header
  // row, which spans the sidebar and the grid) against that row, and the grid
  // toolbar against the grid's pane (the sidebar takes 240 px of the width).
  // H-31: the quick-search hint, shown in the header's flow, wrapped Home/Add
  // and pushed the grid down about 60 px.
  test('at 800 px the table tools and grid toolbar stay inside the pane, and the search hint moves nothing', async ({ page }) => {
    await page.setViewportSize({ width: 800, height: 600 });
    await openWidePosts(page);
    const measure = () => page.evaluate(() => {
      const main = document.getElementById('edit-db-main')!.getBoundingClientRect();
      const tools = document.querySelector('section[aria-label="Table tools"]')!;
      const row = tools.closest('.col-span-full')!.getBoundingClientRect();
      const toolbar = document.querySelector('[role="toolbar"]');
      const els = [
        ...[...tools.querySelectorAll('button, [role="combobox"], input')].map((el) => ({ el, box: row })),
        ...(toolbar ? [...toolbar.querySelectorAll('button, [role="combobox"]')] : []).map((el) => ({ el, box: main })),
      ];
      const out = els
        .map(({ el, box }) => ({ name: (el.getAttribute('aria-label') || el.textContent || el.tagName).trim().slice(0, 40), b: el.getBoundingClientRect(), box }))
        .filter(({ b, box }) => b.width > 0 && (b.left < box.left - 1 || b.right > box.right + 1))
        .map(({ name, b, box }) => `${name} [${Math.round(b.left)}..${Math.round(b.right)}] outside [${Math.round(box.left)}..${Math.round(box.right)}]`);
      const head = document.querySelector('table:has(td[data-col-id]) thead')!.getBoundingClientRect();
      const home = [...tools.querySelectorAll('button')].find((el) => el.textContent?.trim() === 'Home')!.getBoundingClientRect();
      // A clipped row (overflow hidden) keeps its buttons' boxes inside but
      // cuts them off: its scroll width says so.
      const clipped = [tools, toolbar, ...tools.querySelectorAll('div')]
        .filter((el): el is Element => !!el && el.scrollWidth - el.clientWidth > 1 && getComputedStyle(el).overflowX !== 'visible')
        .map((el) => `${el.getAttribute('aria-label') ?? el.getAttribute('data-testid') ?? el.tagName} scrolls ${el.scrollWidth - el.clientWidth}px`);
      return { counted: els.length, out, clipped, headTop: head.top, homeTop: home.top };
    });
    const before = await measure();
    expect(before.counted).toBeGreaterThanOrEqual(8);
    expect(before.out).toEqual([]);
    expect(before.clipped).toEqual([]);

    // Filter on an empty box: the hint shows, and the layout stays where it was.
    await page.locator('section[aria-label="Table tools"]').getByRole('button', { name: /Filter/ }).click();
    await expect(page.locator('#quick-search-hint')).toBeVisible();
    const after = await measure();
    expect(after.out).toEqual([]);
    expect(after.clipped).toEqual([]);
    expect(Math.abs(after.headTop - before.headTop), 'grid moved by the hint').toBeLessThanOrEqual(1);
    expect(Math.abs(after.homeTop - before.homeTop), 'Home moved by the hint').toBeLessThanOrEqual(1);
  });

  // UI-059: at 375px the table name was squeezed to "Cust" and no grid row was
  // on screen; at 200% zoom of 1280x720 (a 640x360 viewport) the same.
  for (const [width, height] of [[375, 667], [640, 360]] as const) {
    test(`at ${width}x${height} the table name is whole and grid rows are on screen`, async ({ page }) => {
      // Quick Start picks a table from the sidebar, which starts closed below
      // md; open the table at the default size, then reload it at the small one
      // (the session and the table route survive a reload).
      await openWidePosts(page);
      await page.setViewportSize({ width, height });
      await page.reload();
      await expect(page.getByRole('heading', { name: 'Posts', level: 2 })).toBeVisible({ timeout: 30_000 });
      await expect(dataRows(page).first()).toBeAttached({ timeout: 10_000 });
      await gridSettled(page);
      const m = await page.evaluate(() => {
        const h = [...document.querySelectorAll('h2')].find((el) => el.textContent?.trim() === 'Posts');
        const grid = document.querySelector('table:has(td[data-col-id])');
        let scroller: HTMLElement | null = grid?.parentElement ?? null;
        while (scroller && getComputedStyle(scroller).overflowY === 'visible') scroller = scroller.parentElement;
        // The page may scroll to the grid (reflow allows vertical scrolling);
        // bring the grid's scroller into view the way a user would.
        scroller!.scrollIntoView({ block: 'nearest' });
        const frame = scroller!.getBoundingClientRect();
        const top = Math.max(frame.top, 0);
        const bottom = Math.min(frame.bottom, window.innerHeight);
        const rows = [...document.querySelectorAll('table:has(td[data-col-id]) tbody tr')];
        const visibleRows = rows.filter((r) => {
          const b = r.getBoundingClientRect();
          return b.top >= top - 1 && b.bottom <= bottom + 1;
        }).length;
        return {
          heading: h ? { scroll: h.scrollWidth, client: h.clientWidth, right: h.getBoundingClientRect().right, parentRight: h.parentElement!.getBoundingClientRect().right } : null,
          visibleRows,
        };
      });
      expect(m.heading).not.toBeNull();
      expect(m.heading!.right).toBeLessThanOrEqual(m.heading!.parentRight + 1);
      expect(m.visibleRows).toBeGreaterThanOrEqual(3);
    });
  }

  // R2-24: at 375x667 the header, pane tabs, table tools and grid toolbar took
  // about 415 px before the column headings, and the quick search read
  // "Search Fu".
  test('at 375x667 the chrome above the column headings is compact and the search placeholder whole', async ({ page }) => {
    await openWidePosts(page);
    await page.setViewportSize({ width: 375, height: 667 });
    await page.reload();
    await expect(page.getByRole('heading', { name: 'Posts', level: 2 })).toBeVisible({ timeout: 30_000 });
    await gridSettled(page);
    await expect(page.locator('table:has(td[data-col-id]) thead')).toBeVisible({ timeout: 30_000 });
    const m = await page.evaluate(() => {
      for (const el of document.querySelectorAll<HTMLElement>('*')) if (el.scrollTop) el.scrollTop = 0;
      const head = document.querySelector('table:has(td[data-col-id]) thead')!;
      const box = document.querySelector<HTMLInputElement>('input[type="search"][placeholder^="Search"]')!;
      const style = getComputedStyle(box);
      const ctx = document.createElement('canvas').getContext('2d')!;
      ctx.font = `${style.fontWeight} ${style.fontSize} ${style.fontFamily}`;
      const needed = ctx.measureText(box.placeholder).width + parseFloat(style.paddingLeft) + parseFloat(style.paddingRight);
      return { headTop: head.getBoundingClientRect().top, placeholder: box.placeholder, needed, width: box.clientWidth };
    });
    console.log(`[narrow-375] column headings at ${Math.round(m.headTop)} px; placeholder "${m.placeholder}" needs ${Math.round(m.needed)} of ${m.width} px`);
    expect(m.headTop, 'px of chrome above the column headings').toBeLessThanOrEqual(330);
    expect(m.needed, `"${m.placeholder}" fits its box`).toBeLessThanOrEqual(m.width);
    // The narrowed controls keep their names.
    for (const name of ['Go to record', 'Visualize', 'Export', 'Columns', 'Home', 'Filter']) {
      await expect(page.getByRole('button', { name, exact: false }).first()).toBeAttached();
    }
    // H-51: one pane select, inside the window, in place of a button row that ran off its edge.
    const paneSelect = page.getByRole('combobox', { name: 'Editor pane' });
    await expect(paneSelect).toBeVisible();
    await expect(page.locator('.bifrost-pane-button').first()).toBeHidden();
    const right = await paneSelect.evaluate((el) => el.getBoundingClientRect().right);
    expect(right).toBeLessThanOrEqual(375);
  });
});
