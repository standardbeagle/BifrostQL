import { test, expect, Page } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import { runQuickstart, openTable, dataGrid } from './helpers';

/**
 * LLM slice C6: the Metadata pane. A profile made in the pane hides a column; applying it binds
 * the profile, the shell switches to it, and the Data grid under that profile no longer has the
 * column, while the raw database still does. The quickstart CRM's contacts table carries email.
 */

async function openMetadata(page: Page): Promise<void> {
  const button = page.getByRole('button', { name: 'Metadata', exact: true });
  await expect(button).toBeVisible({ timeout: 20_000 });
  await button.click();
  await expect(button).toHaveAttribute('aria-pressed', 'true');
}

test('hide a column, apply, and the Data grid under that profile no longer shows it', async ({ page }) => {
  await runQuickstart(page, 'CRM');
  await openTable(page, 'contacts');
  await expect(dataGrid(page).locator('thead th[data-col-id="email"]')).toBeVisible();

  await openMetadata(page);
  const pane = page.locator('.bifrost-metadata-pane');
  // The CRM quickstart ships a profile of its own; it is offered as a copy, not edited in place.
  await expect(pane.getByRole('button', { name: /Copy Showcase/ })).toBeVisible();
  await pane.getByRole('button', { name: 'New profile' }).click();
  await pane.getByLabel('Profile name').fill('c6-no-email');
  await pane.getByLabel('Label', { exact: true }).fill('Contacts without email');
  await pane.getByRole('switch', { name: 'Expose to assistant: contacts' }).check();
  await pane.getByRole('button', { name: 'Edit contacts' }).click();
  const emailSwitch = pane.getByRole('switch', { name: 'Visible: contacts.email' });
  await expect(emailSwitch).toBeChecked();
  await emailSwitch.uncheck();

  // A typo in the Rules tab is refused, naming the rule and the validator's own words.
  await pane.getByRole('tab', { name: 'Rules' }).click();
  const rules = pane.getByLabel('Rules, one per line');
  await expect(rules).toHaveValue('main.contacts { chat-connector: explore }\nmain.contacts.email { visibility: hidden }');
  await rules.fill('main.contacts { chat-connector: explore }\nmain.contacts.email { visibilty: hidden }');
  await pane.getByRole('button', { name: 'Validate' }).click();
  const problems = pane.getByRole('alert');
  await expect(problems).toContainText('Rule 2');
  await expect(problems).toContainText('[visibilty]: unrecognized column metadata key');
  await rules.fill('main.contacts { chat-connector: explore }\nmain.contacts.email { visibility: hidden }');
  await pane.getByRole('tab', { name: 'Tables' }).click();
  await pane.getByRole('button', { name: 'Validate' }).click();
  await expect(pane.getByRole('status')).toHaveText('The profile is valid.');

  // What the assistant sees: email leaves the aggregate tool, marked removed.
  const assistant = page.getByRole('region', { name: 'What the assistant sees' });
  const columns = assistant.getByRole('list', { name: 'Columns of aggregate_contacts' });
  await expect(columns.locator('del', { hasText: 'email' })).toBeVisible();
  await expect(columns.getByText('first_name', { exact: true })).toBeVisible();

  const scan = await new AxeBuilder({ page }).include('.bifrost-metadata-pane')
    .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa', 'best-practice']).analyze();
  expect(scan.violations.filter((v) => v.impact === 'serious' || v.impact === 'critical').map((v) => `${v.id}: ${v.nodes[0]?.target.join(' ')}`)).toEqual([]);

  await pane.getByRole('button', { name: 'Apply' }).click();
  const confirm = page.getByRole('dialog');
  await expect(confirm).toContainText('main.contacts.email { visibility: hidden }');
  await confirm.getByRole('button', { name: 'Apply' }).click();
  await expect(pane.getByRole('status')).toContainText('Applied "Contacts without email"');

  // The shell selected the applied profile; the Data grid under it has no email column.
  await expect(page.getByLabel('Profile', { exact: true })).toHaveValue('c6-no-email');
  await page.getByRole('button', { name: 'Data', exact: true }).click();
  await openTable(page, 'contacts');
  await expect(dataGrid(page).locator('thead th[data-col-id="first_name"]')).toBeVisible();
  await expect(dataGrid(page).locator('thead th[data-col-id="email"]')).toHaveCount(0);

  // The raw database still has it: the profile is a view, not a change to the data.
  await page.getByLabel('Profile', { exact: true }).selectOption({ label: 'Database (raw)' });
  await openTable(page, 'contacts');
  await expect(dataGrid(page).locator('thead th[data-col-id="email"]')).toBeVisible();
});

// A-06: at 375 px the profiles rail and "What the assistant sees" kept their widths beside the
// editor, so a new profile's form had no width at all (its fields clipped to a 32 px strip).
for (const [width, height] of [[375, 667], [640, 360]] as const) {
  test(`at ${width}x${height} a new profile's editor has room for its name, tabs and rules`, async ({ page }) => {
    await runQuickstart(page, 'CRM');
    await page.setViewportSize({ width, height });
    // Under 640 px the pane buttons fold into one select.
    if (width < 640) await page.getByRole('combobox', { name: 'Editor pane' }).selectOption({ label: 'Metadata' });
    else await openMetadata(page);
    const pane = page.locator('.bifrost-metadata-pane');
    await pane.getByRole('button', { name: 'New profile' }).click();

    const editor = page.getByRole('form', { name: 'Profile editor' });
    const name = pane.getByLabel('Profile name');
    await name.scrollIntoViewIfNeeded();
    await expect(name).toBeVisible();
    const viewport = width;
    for (const target of [editor, name]) {
      const box = (await target.boundingBox())!;
      expect(box.x).toBeGreaterThanOrEqual(0);
      expect(box.x + box.width).toBeLessThanOrEqual(viewport + 0.5);
    }
    // Most of a phone's width; beside the rail on a 640 px window, still a usable form.
    const usable = Math.min(width * 0.75, 360);
    expect((await editor.boundingBox())!.width).toBeGreaterThan(usable);
    expect((await name.boundingBox())!.width).toBeGreaterThan(150);
    await name.fill('narrow-profile');
    await expect(name).toHaveValue('narrow-profile');

    // The Rules tab, the finding's sibling: the textarea spans the editor.
    await pane.getByRole('tab', { name: 'Rules' }).click();
    const rules = pane.getByLabel('Rules, one per line');
    await rules.scrollIntoViewIfNeeded();
    const rulesBox = (await rules.boundingBox())!;
    expect(rulesBox.width).toBeGreaterThan(usable);
    expect(rulesBox.x + rulesBox.width).toBeLessThanOrEqual(viewport + 0.5);

    // "What the assistant sees" is still on the page, under the editor rather than beside it.
    const assistant = page.getByRole('region', { name: 'What the assistant sees' });
    await assistant.scrollIntoViewIfNeeded();
    const assistantBox = (await assistant.boundingBox())!;
    expect(assistantBox.y).toBeGreaterThanOrEqual((await editor.boundingBox())!.y + (await editor.boundingBox())!.height - 1);
  });
}
