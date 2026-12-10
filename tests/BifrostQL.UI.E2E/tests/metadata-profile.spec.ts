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
