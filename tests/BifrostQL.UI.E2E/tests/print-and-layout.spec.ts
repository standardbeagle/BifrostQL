import { test, expect, Page, Locator } from '@playwright/test';
import { dataRows, gridSettled, openAddRow, openTable, runQuickstart, sqlRows } from './helpers';
import { compact, readPdfText } from './pdf-text';

/**
 * Printing and visual-consistency bugs from UI review round 1, checked on the
 * real server and in Chromium's own print-to-PDF (the page box, where a page
 * counter lives, exists only on paper):
 *  - R1-07: a printed report read "Page 0 of 0" on every page;
 *  - R1-08: subtotals printed the raw key "_count.count", the NULL group an
 *    empty "country:" heading;
 *  - R1-09: the report's Print/Re-run/Export were bare text, its run time raw ISO;
 *  - R1-10: printing the grid printed the sidebar, toolbar and pager, and only
 *    the rows inside the grid's one-screen scroll box;
 *  - R1-11: dashboard tile controls sat on the title and on each other;
 *  - R1-12: the connection error banner covered the screen under it;
 *  - R1-13: self-referencing FK headers read "Parent Parent ..." and painted
 *    over the next header;
 *  - R1-14: at 375px the open table list left the grid 135px; the SQL history
 *    picker ran off the window;
 *  - R1-15: Add validated with the browser bubble, fields grouped out of order.
 */

type Box = { left: number; right: number; top: number; bottom: number };
const box = async (locator: Locator): Promise<Box> => {
  const b = (await locator.boundingBox())!;
  return { left: b.x, right: b.x + b.width, top: b.y, bottom: b.y + b.height };
};
const overlaps = (a: Box, b: Box) => a.left < b.right - 0.5 && b.left < a.right - 0.5 && a.top < b.bottom - 0.5 && b.top < a.bottom - 0.5;

/**
 * Opens an editor pane. Below 640 px the pane buttons are hidden and one "Editor pane"
 * select takes their place (H-51), so switch through whichever the window shows.
 */
async function openPane(page: Page, name: string): Promise<void> {
  const button = page.getByRole('button', { name, exact: true });
  const select = page.getByRole('combobox', { name: 'Editor pane', exact: true });
  await expect(button.or(select).first()).toBeVisible({ timeout: 20_000 });
  if (await button.isVisible()) {
    await button.click();
    return;
  }
  await select.selectOption({ label: name });
  await expect(select.locator('option:checked')).toHaveText(name);
}

test.describe('Printing (E-commerce)', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'E-commerce');
  });

  test('a printed report numbers its pages and labels its groups and totals', async ({ page }) => {
    await openPane(page, 'Reports');
    await page.getByRole('button', { name: 'New report' }).click();
    const editor = page.getByRole('form', { name: 'Report editor' });
    await editor.getByLabel('Report name').fill('Products by compare price');
    await editor.getByLabel('Report table').selectOption({ label: 'Products' });
    // compare_at_price is NULL on part of the seed: the NULL group's heading.
    await editor.getByLabel('Report group by').selectOption('compare_at_price');
    for (const column of ['Name', 'SKU', 'Price']) await editor.getByRole('checkbox', { name: column, exact: true }).check();
    await editor.getByRole('button', { name: 'Save report' }).click();

    const report = page.locator('.bifrost-report');
    await expect(report.locator('tbody td').first()).toBeVisible({ timeout: 20_000 });

    // R1-09: the actions are the pane's buttons in a toolbar, and the run time
    // reads as a date, not an ISO instant.
    const actions = report.getByRole('toolbar', { name: 'Report actions' });
    for (const name of ['Print', 'Re-run report', 'Export CSV']) await expect(actions.getByRole('button', { name })).toHaveClass(/bifrost-btn/);
    await expect(report.locator('header time')).not.toHaveText(/\d{4}-\d\d-\d\dT\d\d:/);

    const pdf = readPdfText(await page.pdf({ format: 'A4' }));
    const pages = pdf.pages.map(compact);
    // Several pages, so the counter is checked on more than page 1.
    expect(pages.length).toBeGreaterThan(1);
    pages.forEach((text, index) => expect(text, `page ${index + 1}`).toContain(`Page${index + 1}of${pages.length}`));
    const all = pages.join('');
    expect(all).not.toContain('Page0of0');
    // R1-08: totals by name, and the NULL group says so.
    expect(all).not.toContain('_count');
    expect(all).toContain('SubtotalCount:');
    expect(all).toContain('CompareAtPrice:(null)');
    expect(all).toMatch(/TotalCount:\d+/);
    // The report alone: no shell, no actions.
    expect(all).not.toContain('Querybuilder');
    expect(all).not.toContain('ExportCSV');
  });

  /**
   * R2-12: report headers printed customer_id / ordered_at and a foreign key
   * its id. R2-11: a group heading could print alone at the foot of a sheet,
   * its rows on the next ("country: Brazil" on page 1). Where a sheet ends
   * depends on the paper, so the report is printed on many sheet heights:
   * no sheet may end on a group heading.
   */
  test('a report heads its columns with labels, names linked rows, and never strands a group heading', async ({ page }) => {
    await openPane(page, 'Reports');
    await page.getByRole('button', { name: 'New report' }).click();
    const editor = page.getByRole('form', { name: 'Report editor' });
    await editor.getByLabel('Report name').fill('Orders by customer');
    await editor.getByLabel('Report table').selectOption({ label: 'Orders' });
    await editor.getByLabel('Report group by').selectOption('customer_id');
    for (const column of ['Order ID', 'Status', 'Total', 'Ordered At']) await editor.getByRole('checkbox', { name: column, exact: true }).check();
    await editor.getByRole('button', { name: 'Save report' }).click();

    const report = page.locator('.bifrost-report');
    await expect(report.locator('tbody td').first()).toBeVisible({ timeout: 20_000 });
    await expect(report.locator('thead th')).toHaveText(['Order ID', 'Status', 'Total', 'Ordered At']);
    const headings = await report.locator('.bifrost-report__band th').allTextContents();
    expect(headings.length).toBeGreaterThan(5);
    for (const heading of headings) {
      expect(heading).toMatch(/^Customer ID: /);
      // The linked customer's label, not its numeric key.
      expect(heading).not.toMatch(/^Customer ID: \d+$/);
    }
    const bandTexts = [...new Set(headings.map(compact))];

    const stranded: string[] = [];
    let sheets = 0;
    for (let height = 150; height <= 300; height += 10) {
      const pdf = readPdfText(await page.pdf({ width: '210mm', height: `${height}mm` }));
      const pages = pdf.pages.map((text) => compact(text).replace(/Page\d+of\d+/g, ''));
      sheets += pages.length - 1;
      pages.slice(0, -1).forEach((text, index) => {
        const last = bandTexts.find((band) => text.endsWith(band));
        if (last) stranded.push(`${height}mm page ${index + 1}: ${last}`);
      });
    }
    // Control: the report spans many sheet breaks to check.
    expect(sheets).toBeGreaterThan(15);
    expect(stranded).toEqual([]);
  });

  test('a printed grid holds every row of its page and none of the shell', async ({ page }) => {
    await openTable(page, 'products');
    // 50 rows a page: more than the window shows, so a print clipped to the
    // grid's scroll box loses rows.
    await page.getByRole('combobox', { name: 'Rows per page' }).click();
    await page.getByRole('option', { name: '50', exact: true }).click();
    await gridSettled(page);
    await expect(dataRows(page)).toHaveCount(50, { timeout: 10_000 });
    const skus = await dataRows(page).evaluateAll((rows) =>
      rows.map((row) => row.querySelector('td[data-col-id="sku"]')?.textContent?.trim() ?? ''));
    expect(skus.filter(Boolean)).toHaveLength(50);
    // Control: the window really clips the grid (the last row is below it).
    const lastRow = await box(dataRows(page).last());
    expect(lastRow.top).toBeGreaterThan(page.viewportSize()!.height);

    const pdf = readPdfText(await page.pdf({ format: 'A4' }));
    const all = compact(pdf.pages.join(''));
    for (const sku of skus) expect(all, `row ${sku}`).toContain(compact(sku));
    expect(all).toContain('Printedrows1\u201350of');
    expect(all).toContain('Products');
    // No shell: table list, toolbar, pager, app header.
    for (const chrome of ['Searchtables', 'Visualize', 'Rowsperpage', 'Querybuilder', 'Disconnect', 'SearchConversions']) {
      expect(all, chrome).not.toContain(chrome);
    }
  });
});

test.describe('Printed grid layout (E-commerce customers)', () => {
  /**
   * R2-10: the printed grid broke headers into letter stacks ("I/d", "Ema/il"),
   * split emails mid-word, and printed the cells' controls (open in side
   * column, the child-count chip's icon). Laid out at a portrait sheet's width
   * under print media, every word of every printed header and cell stays on
   * one line, and no icon-only control or link icon is visible.
   */
  test('keeps every word whole and prints no cell controls', async ({ page }) => {
    await runQuickstart(page, 'E-commerce');
    await openTable(page, 'customers');
    // A4 portrait less 12 mm margins is ~700 CSS px of paper.
    await page.setViewportSize({ width: 700, height: 900 });
    await page.emulateMedia({ media: 'print' });
    const found = await page.locator('table[data-print="grid"]').evaluate((table) => {
      const visible = (el: Element) => { const r = el.getBoundingClientRect(); return r.width > 0 && r.height > 0 && getComputedStyle(el).visibility !== 'hidden'; };
      const broken: string[] = [];
      let words = 0;
      for (const cell of Array.from(table.querySelectorAll('th, td')).filter(visible)) {
        const walker = document.createTreeWalker(cell, NodeFilter.SHOW_TEXT);
        for (let node = walker.nextNode(); node; node = walker.nextNode()) {
          if (!node.parentElement || !visible(node.parentElement)) continue;
          for (const match of (node.textContent ?? '').matchAll(/\S+/g)) {
            const range = document.createRange();
            range.setStart(node, match.index!);
            range.setEnd(node, match.index! + match[0].length);
            const lines = new Set(Array.from(range.getClientRects()).filter((r) => r.width > 0).map((r) => Math.round(r.top)));
            words++;
            if (lines.size > 1) broken.push(match[0]);
          }
        }
      }
      const controls = Array.from(table.querySelectorAll('td button, td a svg'))
        .filter((el) => visible(el) && !(el.textContent ?? '').trim())
        .map((el) => el.getAttribute('aria-label') ?? el.tagName);
      const headers = Array.from(table.querySelectorAll('th')).filter(visible).map((th) => (th.textContent ?? '').trim());
      const chips = Array.from(table.querySelectorAll('td a[href*="/from/"]')).filter(visible).length;
      return { broken, words, controls, headers, chips };
    });
    // Control: the printed grid has headers, data words and child-count chips to check.
    expect(found.headers).toEqual(expect.arrayContaining(['Email', 'Created At']));
    expect(found.words).toBeGreaterThan(100);
    expect(found.chips).toBeGreaterThan(0);
    expect(found.broken, 'words split across lines').toEqual([]);
    expect(found.controls, 'icon-only controls on paper').toEqual([]);
  });
});

test.describe('Grid headers (E-commerce categories)', () => {
  test('a self-referencing FK header says Parent once and stays in its column', async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await runQuickstart(page, 'E-commerce');
    await openTable(page, 'categories');
    const header = page.locator('th[data-col-id="parent_category_id"]');
    await expect(header.getByRole('button', { name: 'Parent Category ID', exact: true })).toHaveText('Parent Category ID');
    await expect(page.locator('th').filter({ hasText: 'Parent Parent' })).toHaveCount(0);
    // Every header's control ends inside its own cell (R1-13: "...IdImage Url").
    const spill = await page.locator('table:has(td[data-col-id]) th[data-col-id]').evaluateAll((ths) => ths.flatMap((th) => {
      const edge = th.getBoundingClientRect().right;
      const title = th.querySelector('button > span, span');
      return title && title.getBoundingClientRect().right > edge + 1 ? [th.getAttribute('data-col-id')] : [];
    }));
    expect(spill).toEqual([]);
  });
});

test.describe('Dashboards (E-commerce)', () => {
  test('tile titles, controls and content do not collide', async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await runQuickstart(page, 'E-commerce');
    await openPane(page, 'Dashboards');
    for (const name of ['Add chart', 'Add count', 'Add table']) {
      const add = page.getByRole('button', { name });
      await expect(add).toBeEnabled({ timeout: 20_000 });
      await add.click();
    }
    const tiles = page.locator('article.bifrost-dashboard-tile');
    await expect(tiles).toHaveCount(3);
    // R2-13: titled for what they show ("Count of Addresses"), not "Count tile".
    for (const title of await tiles.locator('h3').allTextContents()) expect(title).not.toMatch(/^(Chart|Count|Table) tile$/);
    await expect(tiles.locator('h3').nth(1)).toHaveText(/^Count of /);
    await expect(page.locator('.bifrost-dashboard-table tbody tr').first()).toBeVisible({ timeout: 20_000 });
    await expect(page.locator('.bifrost-dashboard-tile .recharts-wrapper > .recharts-surface').first()).toBeVisible({ timeout: 20_000 });

    for (let i = 0; i < 3; i++) {
      const tile = tiles.nth(i);
      const tileBox = await box(tile);
      const title = await box(tile.locator('h3'));
      const controls = tile.locator('.bifrost-dashboard-tile__controls > *');
      const count = await controls.count();
      expect(count).toBeGreaterThanOrEqual(3);
      const boxes: Box[] = [];
      for (let c = 0; c < count; c++) boxes.push(await box(controls.nth(c)));
      for (const control of boxes) {
        expect(overlaps(control, title), `tile ${i}: a control over the title`).toBe(false);
        expect(control.right).toBeLessThanOrEqual(tileBox.right + 0.5);
      }
      for (let a = 0; a < boxes.length; a++) for (let b = a + 1; b < boxes.length; b++) {
        expect(overlaps(boxes[a], boxes[b]), `tile ${i}: controls ${a} and ${b} overlap`).toBe(false);
      }
    }
    // The chart fits its tile: its drawing ends inside the tile's right edge.
    const chartTile = tiles.filter({ has: page.locator('.recharts-wrapper') }).first();
    const surface = await box(chartTile.locator('.recharts-wrapper > .recharts-surface'));
    expect(surface.right).toBeLessThanOrEqual((await box(chartTile)).right + 0.5);
  });

  // T-05: at a dashboard tile's default width the bar chart's x axis culled
  // overlapping category labels, so orders by status showed some statuses with
  // no name under their bar. Every category keeps a tick, its full name (in the
  // text or, when shortened, in its <title>), and ticks never overlap.
  test('a chart tile names every category on its x axis', async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await runQuickstart(page, 'E-commerce');
    await openPane(page, 'Charts');
    const chart = page.getByRole('region', { name: 'Chart panel' });
    await chart.getByLabel('Chart table').selectOption('orders');
    await chart.getByLabel('Chart dimension').selectOption('status');
    await expect(chart.locator('.bifrost-chart-preview')).toBeVisible({ timeout: 20_000 });
    // Saved charts outlive the test on the shared server: a name of its own
    // keeps it out of saved-objects.spec's "Orders by status" replace flow.
    const name = `Status axis ${Date.now()}`;
    await chart.getByLabel('Chart name').fill(name);
    await chart.getByRole('button', { name: 'Save chart' }).click();
    await expect(chart.getByText(`Saved "${name}".`)).toBeVisible();

    await openPane(page, 'Dashboards');
    const add = page.getByRole('button', { name: 'Add chart' });
    await expect(add).toBeEnabled({ timeout: 20_000 });
    await add.click();
    const tile = page.locator('article.bifrost-dashboard-tile').first();
    await tile.getByLabel(/^Saved chart for /).selectOption({ label: name });
    const ticks = tile.locator('.recharts-xAxis-tick-labels text');
    const statuses = ['cancelled', 'delivered', 'pending', 'processing', 'refunded', 'shipped'];
    await expect(ticks).toHaveCount(statuses.length, { timeout: 20_000 });

    const shown = await ticks.evaluateAll((texts) => texts.map((text) => {
      const rect = text.getBoundingClientRect();
      return {
        name: text.querySelector('title')?.textContent ?? text.textContent ?? '',
        rotated: /rotate\((?!0[,)])/.test(text.getAttribute('transform') ?? ''),
        x: Number(text.getAttribute('x')), left: rect.left, right: rect.right,
        fontSize: parseFloat(getComputedStyle(text).fontSize),
      };
    }));
    expect(shown.map((tick) => tick.name).sort()).toEqual(statuses);
    shown.sort((a, b) => a.x - b.x);
    for (let i = 1; i < shown.length; i++) {
      const [before, after] = [shown[i - 1], shown[i]];
      if (before.rotated) expect(after.x - before.x, `ticks ${before.name} and ${after.name} are closer than a line`).toBeGreaterThanOrEqual(before.fontSize);
      else expect(after.left, `ticks ${before.name} and ${after.name} overlap`).toBeGreaterThanOrEqual(before.right - 0.5);
    }
  });
});

test.describe('Connection error banner', () => {
  test('on the welcome screen it pushes the logo and title down instead of covering them', async ({ page }) => {
    // Two failed health checks (one at load, one 5 s later) raise the banner
    // on whatever screen is showing; the review saw it over the welcome logo.
    // A window shorter than the welcome screen starts it at the top, as a
    // list of saved servers did in the review.
    await page.setViewportSize({ width: 1280, height: 480 });
    await page.route('**/api/health', (route) => route.abort());
    await page.goto('/');
    const banner = page.locator('.bifrost-error-banner');
    await expect(banner).toBeVisible({ timeout: 20_000 });
    await banner.evaluate((el) => Promise.all(el.getAnimations().map((a) => a.finished)));
    const bannerBox = await box(banner);
    for (const target of [page.locator('.welcome-logo-icon'), page.locator('.welcome-title'), page.locator('.welcome-subtitle')]) {
      expect(overlaps(bannerBox, await box(target))).toBe(false);
    }
  });

  test('sits above the screen it reports on instead of covering it', async ({ page }) => {
    // A connect that fails raises the banner over the form it came from. A server
    // provider no longer gets that far in a browser (H-55: Connect is disabled and a
    // note says a server needs the desktop app), so fail the one connect a browser
    // tab makes: a SQLite file that is not there (/api/sqlite/connect refuses it).
    await page.goto('/');
    await page.getByRole('button', { name: 'Connect', exact: true }).click();
    await page.getByRole('button', { name: /SQLite/ }).first().click();
    const form = page.getByRole('form');
    await expect(form).toBeVisible();
    await form.getByRole('checkbox', { name: 'Use connection string' }).check();
    await form.getByRole('textbox', { name: 'Connection String' })
      .fill('Data Source=/nonexistent-bifrost-e2e/no-such-dir/missing.db');
    await form.getByRole('button', { name: 'Connect', exact: true }).click();
    const banner = page.locator('.bifrost-error-banner');
    await expect(banner).toBeVisible({ timeout: 30_000 });
    // The form is taller than the window and Connect sat at its foot: the
    // banner is on screen there (it sticks to the top of the window). Compare
    // the layout at the top of the screen once its slide-in has finished.
    await banner.evaluate((el) => Promise.all(el.getAnimations().map((a) => a.finished)));
    expect((await box(banner)).top).toBeGreaterThanOrEqual(-0.5);
    await page.evaluate(() => window.scrollTo(0, 0));
    const bannerBox = await box(banner);
    // The screen's first control and heading are below the banner, not under it.
    for (const target of [page.getByRole('button', { name: /Back/ }).first(), form.getByRole('heading').first()]) {
      expect(overlaps(bannerBox, await box(target))).toBe(false);
    }
  });
});

test.describe('Narrow window (375px)', () => {
  // Quick Start waits for the table list, which starts closed below md: start
  // at the default size, then narrow the window and reload (the session and
  // the route survive a reload), as layout-fit does.
  async function narrow(page: Page, table?: string) {
    await runQuickstart(page, 'E-commerce');
    if (table) await openTable(page, table);
    await page.setViewportSize({ width: 375, height: 667 });
    await page.reload();
  }

  test('the open table list lies over the grid, and picking a table gives the grid the width back', async ({ page }) => {
    await narrow(page, 'customers');
    await expect(dataRows(page).first()).toBeAttached({ timeout: 30_000 });
    const link = page.locator('a.plain-link[href="/products"]').first();
    await expect(link).toBeHidden();
    await page.getByRole('button', { name: 'Toggle sidebar' }).click();
    await expect(link).toBeVisible();
    // Open, it covers the grid rather than squeezing it.
    const mainOpen = await box(page.locator('#edit-db-main'));
    expect(mainOpen.right - mainOpen.left).toBeGreaterThan(330);
    expect((await box(page.getByRole('navigation', { name: 'Tables' }))).right).toBeLessThanOrEqual(375);
    // Picking a table closes the drawer, and the grid has the window's width.
    await openTable(page, 'products');
    await expect(link).toBeHidden();
    const main = await box(page.locator('#edit-db-main'));
    expect(main.right - main.left).toBeGreaterThan(330);
    // No control outside a scroll box (the grid's, the pane buttons' sideways
    // strip, R2-24) runs past the window's edge.
    const overflow = await page.evaluate(() => [...document.querySelectorAll('button, select, input')]
      .filter((el) => !el.closest('table') && (el as HTMLElement).offsetParent !== null && el.getBoundingClientRect().right > window.innerWidth + 1)
      .filter((el) => { for (let p = el.parentElement; p; p = p.parentElement) if (/auto|scroll/.test(getComputedStyle(p).overflowX)) return p.getBoundingClientRect().right > window.innerWidth + 1; return true; })
      .map((el) => el.getAttribute('aria-label') ?? el.textContent?.trim()));
    expect(overflow).toEqual([]);
  });

  test('narrowing the window closes the table list instead of leaving it over the grid', async ({ page }) => {
    // No reload: the open state carried from the wide window, where the list
    // is a column, used to leave the drawer lying over the grid.
    await runQuickstart(page, 'E-commerce');
    await openTable(page, 'customers');
    const link = page.locator('a.plain-link[href="/products"]').first();
    await expect(link).toBeVisible();
    await page.setViewportSize({ width: 375, height: 667 });
    await expect(link).toBeHidden();
    await expect(dataRows(page).first()).toBeVisible();
    // The toggle still opens it.
    await page.getByRole('button', { name: 'Toggle sidebar' }).click();
    await expect(link).toBeVisible();
  });

  test('narrowing the window with focus in the table list hands focus to the grid', async ({ page }) => {
    // Desktop-UI film: the table was picked in the list, so focus sat on its
    // link; narrowing hid the list, and focus fell to <body> with it. It goes
    // to the grid region, never to the list's search box.
    await runQuickstart(page, 'E-commerce');
    const link = page.locator('a.plain-link[href="/customers"]').first();
    await link.click();
    await gridSettled(page);
    await expect(link).toBeFocused();
    await page.setViewportSize({ width: 700, height: 667 });
    await expect(link).toBeHidden();
    await expect(page.locator('#edit-db-main')).toBeFocused();

    // Picking a table in the opened drawer closes it and does the same.
    await page.getByRole('button', { name: 'Toggle sidebar' }).click();
    const orders = page.locator('a.plain-link[href="/orders"]').first();
    await orders.click();
    await expect(orders).toBeHidden();
    await expect(page.locator('#edit-db-main')).toBeFocused();
  });

  // A-22, A-23: beside its saved list, the dashboard's Name field ran 79 px and
  // the report editor's Table selector 16 px past a 375 px window, reachable
  // only by scrolling the pane sideways. At 375 and 640 px each fits, with no
  // sideways scroll in its pane.
  for (const width of [375, 640]) {
    test(`the dashboard name and the report table selector fit a ${width} px window`, async ({ page }) => {
      await runQuickstart(page, 'E-commerce');
      await page.setViewportSize({ width, height: 667 });
      const fits = async (control: Locator, pane: Locator) => {
        await expect(control).toBeVisible({ timeout: 20_000 });
        expect((await box(control)).right).toBeLessThanOrEqual(width + 0.5);
        const sideways = await pane.evaluate((el) => [...el.querySelectorAll('*'), el].some((node) => node.scrollWidth > node.clientWidth + 1 && /auto|scroll/.test(getComputedStyle(node).overflowX)));
        expect(sideways).toBe(false);
      };
      await openPane(page, 'Dashboards');
      await fits(page.getByLabel('Dashboard name'), page.locator('.bifrost-dashboard-pane'));
      await openPane(page, 'Reports');
      await page.getByRole('button', { name: 'New report' }).click();
      const table = page.getByLabel('Report table');
      // A select is as wide as its longest option, whichever is chosen.
      await table.selectOption({ index: 1 });
      await fits(table, page.locator('.bifrost-reports-pane'));
      await fits(page.getByLabel('Report group by'), page.locator('.bifrost-reports-pane'));
    });
  }

  test('the SQL history picker stays inside the window', async ({ page }) => {
    await narrow(page);
    await openPane(page, 'SQL');
    const history = page.getByRole('combobox', { name: /Run a previous statement/ });
    await expect(history).toBeVisible({ timeout: 30_000 });
    expect((await box(history)).right).toBeLessThanOrEqual(375 + 0.5);
  });
});

test.describe('Add dialog (E-commerce products)', () => {
  test('validates inline like Edit, and lists fields in column order', async ({ page }) => {
    await runQuickstart(page, 'E-commerce');
    await openTable(page, 'products');
    const dialog = await openAddRow(page);
    await expect(dialog.locator('form')).toHaveJSProperty('noValidate', true);

    // Fields in the table's column order.
    const columns = (await sqlRows(page, 'PRAGMA table_info(products)')).map((row) => String(row.name));
    const ids = await dialog.locator('form [id]').evaluateAll((els) => els.map((el) => el.id));
    const shown = columns.filter((column) => ids.includes(column));
    expect(shown.length).toBeGreaterThan(4);
    const positions = shown.map((column) => ids.indexOf(column));
    expect(positions).toEqual([...positions].sort((a, b) => a - b));

    // An empty submit names the required fields inline and focuses the first.
    await dialog.getByRole('button', { name: 'Create' }).click();
    const firstInvalid = dialog.locator('[aria-invalid="true"]').first();
    await expect(firstInvalid).toBeVisible();
    await expect(firstInvalid).toBeFocused();
    expect(await dialog.locator('[role="alert"]').count()).toBeGreaterThan(1);
  });
});
