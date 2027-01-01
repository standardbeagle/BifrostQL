import { test, expect, Page } from '@playwright/test';
import { runQuickstart } from './helpers';

/**
 * The three editor panes that run over the desktop bridge rather than GraphQL:
 * the raw SQL console, the visual query builder, and the form builder.
 *
 * They are gated on the bridge being reachable. In the desktop app that is
 * Photino's `window.external`; here the server is started with
 * `--enable-http-bridge` (see global-setup), which exposes the SAME handler
 * instances over loopback HTTP. So these tests drive the shipped handlers —
 * exec-sql-script, get-builder-schema, build-sql, build-and-exec — not a stand-in.
 *
 * DOM facts these tests rely on, read off the running pane:
 *  - Pane switching is a toolbar button per pane, exact-named.
 *  - The SQL console is a CodeMirror editor (`.cm-content`) plus a Run button.
 *  - The query-builder palette adds tables via buttons labelled
 *    `Add <Table name>`, and removes them via `Remove <Table name>` (the
 *    schema is added in parentheses only when two schemas share the name).
 *  - Column projection is plain `input[type=checkbox]` inside the table card.
 *  - The form builder picks its table with a native <select> of qualified names.
 *
 * Every pane shown stays mounted (hidden) behind the active one, so text
 * assertions are scoped to their pane (`.sql-console`, `.qbe`).
 *
 * The panes only exist once a database is bound in this client session, so every
 * test runs Quick Start first.
 */

type PaneName = 'Data' | 'SQL' | 'Query builder' | 'Form builder';

async function openPane(page: Page, name: PaneName): Promise<void> {
  const button = page.getByRole('button', { name, exact: true });
  await expect(button).toBeVisible({ timeout: 20_000 });
  await button.click();
}

/** Adds a table to the design canvas from the palette. */
async function addTable(page: Page, table: string): Promise<void> {
  const add = page.getByRole('button', { name: `Add ${table}` });
  await expect(add).toBeVisible({ timeout: 20_000 });
  await add.click();
  // The card carries the matching Remove control once it is on the canvas.
  await expect(page.getByRole('button', { name: `Remove ${table}` }))
    .toBeVisible({ timeout: 10_000 });
}

test.describe('Desktop bridge panes (E-commerce)', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'E-commerce');
  });

  test('the bridge panes are present once a bridge is reachable', async ({ page }) => {
    // Guards the gate itself. If the availability probe regresses, every other
    // test here fails as "button not found", which hides the real cause.
    for (const pane of ['Data', 'SQL', 'Query builder', 'Form builder'] as const) {
      await expect(page.getByRole('button', { name: pane, exact: true }))
        .toBeVisible({ timeout: 20_000 });
    }
  });

  test('SQL console runs a query and renders the result grid', async ({ page }) => {
    await openPane(page, 'SQL');

    const editor = page.locator('.cm-content').first();
    await expect(editor).toBeVisible({ timeout: 10_000 });
    await editor.click();
    await page.keyboard.type('SELECT name, price FROM products ORDER BY price DESC LIMIT 3');

    await page.getByRole('button', { name: /^Run/ }).click();

    // The status line proves the statement executed, rather than the editor
    // merely having accepted the text.
    const sqlPane = page.locator('.sql-console');
    await expect(sqlPane.getByText(/\b3 rows\b/)).toBeVisible({ timeout: 20_000 });

    // Headers come from the query's own projection, so they also show the result
    // travelled back through the bridge intact.
    await expect(sqlPane.getByText('name', { exact: true }).first()).toBeVisible();
    await expect(sqlPane.getByText('price', { exact: true }).first()).toBeVisible();
  });

  test('SQL console surfaces a bad statement as an error, not a blank grid', async ({ page }) => {
    await openPane(page, 'SQL');

    const editor = page.locator('.cm-content').first();
    await editor.click();
    // On the buffer's second line, so the error's location has to be read, not assumed.
    await page.keyboard.type('SELECT 1;');
    await page.keyboard.press('Enter');
    await page.keyboard.type('SELECT * FROM no_such_table_here');
    const failed = page.waitForResponse(
      (r) => r.url().endsWith('/_bridge/exec-sql-script') && r.request().postData()?.includes('no_such_table_here') === true,
    );
    await page.getByRole('button', { name: /^Run/ }).click();

    // UI-027: the database refusing the caller's SQL is an answer about that statement, never a 500.
    const answer = await failed;
    expect(answer.status()).toBe(200);
    const { outcomes } = (await answer.json()).result;
    expect(outcomes).toHaveLength(2);
    expect(outcomes[0].error).toBeUndefined();
    expect(outcomes[1].error.message).toMatch(/no_such_table_here/);
    // A swallowed error would leave the pane looking like an empty result set.
    await expect(page.locator('.sql-console').getByText(/no such table|no_such_table_here|error/i).first())
      .toBeVisible({ timeout: 20_000 });
    // UI-027: the head named "offset 9" (a buffer index); it names the line.
    await expect(page.locator('.sql-console').getByText(/Statement 2 · error at line 2\b/)).toBeVisible();
  });

  // The console sent each statement on its own connection, so the rollback had nothing to undo.
  test('SQL console rolls a transaction back, and says so when the script leaves it open', async ({ page }) => {
    const runThenCount = async (script: string) => {
      const editor = page.locator('.cm-content').first();
      await editor.click();
      await page.keyboard.press('ControlOrMeta+a');
      await page.keyboard.insertText(`${script}\nSELECT count(*) AS zeroed FROM products WHERE price = -1;`);
      await page.getByRole('button', { name: /^Run/ }).click();
    };
    await openPane(page, 'SQL');

    await runThenCount('BEGIN; UPDATE products SET price = -1; ROLLBACK;');
    await expect(page.getByRole('region', { name: 'Statement 4 results, 1 row' }).getByText('0', { exact: true })).toBeVisible();
    await expect(page.locator('.sql-console').getByRole('alert')).toHaveCount(0);

    await runThenCount('BEGIN; UPDATE products SET price = -1;');
    await expect(page.locator('.sql-console').getByRole('alert')).toHaveText(
      'The transaction was not committed when the run ended, so it was rolled back. None of its changes were saved.');
    await runThenCount('');
    await expect(page.getByRole('region', { name: 'Statement 1 results, 1 row' }).getByText('0', { exact: true })).toBeVisible();
  });

  test('query builder derives the join between two related tables', async ({ page }) => {
    await openPane(page, 'Query builder');

    // The palette is populated from the loaded model via get-builder-schema.
    await addTable(page, 'Orders');
    await addTable(page, 'Customers');

    // The builder's headline behaviour: the FK is inferred, never typed.
    await expect(
      page.getByText('Orders.customer_id = Customers.customer_id', { exact: true })
    ).toBeVisible({ timeout: 20_000 });

    // UI-039: with a join and the criteria grid below it, the canvas collapsed
    // to one row and clipped each card's column list. The whole card fits.
    const canvas = page.locator('.qbe-canvas');
    const card = canvas.locator('.qbe-table-box').first();
    const [canvasBox, cardBox] = [await canvas.boundingBox(), await card.boundingBox()];
    expect(cardBox!.height).toBeGreaterThan(60);
    expect(canvasBox!.y + canvasBox!.height).toBeGreaterThanOrEqual(cardBox!.y + cardBox!.height);
  });

  test('query builder generates SQL for the designed query', async ({ page }) => {
    await openPane(page, 'Query builder');
    await addTable(page, 'Products');

    // Project a column: the builder refuses to build a query that selects
    // nothing, so skipping this only ever exercises the validation path.
    await page.locator('input[type=checkbox]').first().check();

    await page.getByRole('button', { name: 'View SQL' }).click();

    // build-sql returns a real SELECT for the active dialect.
    // Scoped to the builder: the grid pane stays mounted (hidden) behind it, and
    // its "(Select)" heading also matches /select/.
    const builder = page.locator('.qbe');
    await expect(builder.getByText(/select\b/i).first()).toBeVisible({ timeout: 20_000 });
    await expect(builder.getByText(/\bfrom\b/i).first()).toBeVisible();
  });

  test('query builder runs the designed query and returns rows', async ({ page }) => {
    await openPane(page, 'Query builder');
    await addTable(page, 'Products');
    await page.locator('input[type=checkbox]').first().check();

    await page.getByRole('button', { name: 'Run', exact: true }).click();

    // build-and-exec goes all the way to the database and back, so a result grid
    // appears and the "must show at least one column" validation does not.
    await expect(page.getByText(/must show at least one column/i)).toHaveCount(0);
    await expect(page.locator('.qbe table').first()).toBeVisible({ timeout: 20_000 });
    // The count is worded by rowCount ("1 row", "N rows"), never "row(s)".
    const toolbar = page.locator('.bifrost-qbe-toolbar');
    await expect(toolbar).toContainText(/\d[\d,]* rows?$/);
    await expect(toolbar).not.toContainText('row(s)');
  });

  test('query builder reports an unrelated pair rather than inventing a join', async ({ page }) => {
    await openPane(page, 'Query builder');

    // products and customers have no direct FK between them. The builder must
    // not fabricate one — a silently-invented join would produce a wrong result
    // set that looks perfectly plausible.
    await addTable(page, 'Products');
    await addTable(page, 'Customers');

    await expect(
      page.getByText('Products.customer_id = Customers.customer_id', { exact: true })
    ).toHaveCount(0);
  });

  // UI-033/034: a pane switch unmounted the SQL console and the query builder,
  // so the typed SQL, its result, and the design on the canvas were gone when
  // the user came back.
  test('SQL text, its result and a builder design survive a pane switch', async ({ page }) => {
    await openPane(page, 'SQL');
    const editor = page.locator('.sql-console .cm-content');
    await editor.click();
    await page.keyboard.type('SELECT name FROM products ORDER BY name LIMIT 2');
    await page.getByRole('button', { name: /^Run/ }).click();
    const summary = page.locator('.sql-console').getByText(/\b2 rows\b/);
    await expect(summary).toBeVisible({ timeout: 20_000 });

    await openPane(page, 'Query builder');
    await addTable(page, 'Products');
    await openPane(page, 'SQL');

    await expect(editor).toHaveText('SELECT name FROM products ORDER BY name LIMIT 2');
    await expect(summary).toBeVisible();

    await openPane(page, 'Query builder');
    await expect(page.getByRole('button', { name: 'Remove Products' })).toBeVisible();
  });

  test('form builder lists the model tables and opens one', async ({ page }) => {
    await openPane(page, 'Form builder');

    // The picker shows humanized names ("Products") and keeps the qualified name as each
    // option's value, so find it by value: matching visible text broke when c31905e1
    // humanized the labels.
    const picker = page.locator('select:has(option[value="main.products"])').first();
    await expect(picker).toBeVisible({ timeout: 20_000 });

    await picker.selectOption('Products');

    // Choosing a table replaces the empty state with the form surface.
    await expect(page.getByText(/Choose a table to start a form/i))
      .toHaveCount(0, { timeout: 20_000 });
  });

  test('Disconnect asks before dropping unsaved SQL, and is one click when nothing is unsaved (UI-051)', async ({ page }) => {
    const disconnect = page.getByRole('button', { name: 'Disconnect', exact: true });

    await openPane(page, 'SQL');
    const editor = page.locator('.cm-content').first();
    await expect(editor).toBeVisible({ timeout: 10_000 });
    await editor.click();
    await page.keyboard.type('SELECT 1');

    await disconnect.click();
    const dialog = page.getByRole('dialog', { name: 'Discard unsaved work?' });
    await expect(dialog).toBeVisible();
    await expect(dialog).toContainText('SQL console text');

    // Cancel: still connected, the text still there.
    await dialog.getByRole('button', { name: 'Cancel' }).click();
    await expect(dialog).toBeHidden();
    await expect(editor).toHaveText('SELECT 1');

    // Clear the text: nothing unsaved, so Disconnect goes straight to Welcome.
    await editor.click();
    await page.keyboard.press('ControlOrMeta+a');
    await page.keyboard.press('Delete');
    // An empty CodeMirror reports its placeholder as text; the placeholder
    // element showing is the "nothing typed" signal (Run stays enabled and says
    // what to type, R2-23).
    await expect(page.locator('.sql-console .cm-placeholder')).toBeVisible();
    await disconnect.click();
    await expect(page.getByText('Try it now')).toBeVisible({ timeout: 15_000 });
    await expect(page.getByRole('dialog')).toHaveCount(0);
  });
});
