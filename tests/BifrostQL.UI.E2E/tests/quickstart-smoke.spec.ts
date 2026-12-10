import { test, expect } from '@playwright/test';
import { runQuickstart, openTable, dataRows } from './helpers';

/**
 * Per-schema quickstart smoke: every example database creates, binds, and
 * renders its full table list with browseable data. Also guards the
 * duplicate-PK join-alias rendering regression. Implicitly covers the
 * dbJoinSchema.fieldName schema fix — without it the editor fails to render
 * at all (introspection error), so every assertion here would fail.
 */

const SCHEMAS: { displayName: string; tables: string[] }[] = [
  { displayName: 'Blog', tables: ['authors', 'categories', 'posts', 'tags', 'post_tags', 'comments'] },
  { displayName: 'E-Commerce', tables: ['categories', 'customers', 'addresses', 'products', 'orders', 'order_items', 'reviews'] },
  { displayName: 'CRM', tables: ['deal_stages', 'companies', 'contacts', 'deals', 'activities', 'notes'] },
  { displayName: 'Classroom', tables: ['instructors', 'courses', 'students', 'enrollments', 'assignments', 'submissions'] },
  { displayName: 'Project Tracker', tables: ['workspaces', 'members', 'projects', 'sections', 'tasks', 'labels', 'task_labels', 'task_assignments'] },
  // sensors links to the PK-less view sensor_reading_stats (UI-006: a guessed
  // `id` key failed its grid query with "Cannot query field 'id'").
  { displayName: 'IoT Sensors', tables: ['manufacturers', 'sensor_models', 'locations', 'sensors', 'sensor_readings', 'alerts'] },
];

// Every table is also checked for a GraphQL error on screen: tables whose FK
// label column equals the PK (Classroom assignments, submissions, enrollments;
// Project Tracker labels, task_labels; IoT Sensors sensors) regressed when a
// DistinctBy(c => c.DbName) dropped the duplicate alias.
//
// One quickstart per schema. The checks only read, so every table opens in the
// database that one quickstart created, a step per table naming the one that
// failed. This used to be a test, and a fresh quickstart, per table: 51 tests,
// 45 of them repeating their schema's setup (~3 of the suite's 22 minutes).
for (const schema of SCHEMAS) {
  test(`${schema.displayName} quickstart creates the database, lists every table and loads each one`, async ({ page }) => {
    await runQuickstart(page, schema.displayName);
    for (const table of schema.tables) {
      await expect(
        page.locator(`a.plain-link[href="/${table}"]`),
        `sidebar should link to '${table}'`
      ).toHaveCount(1);
    }
    for (const table of schema.tables) {
      await test.step(`loads data rows for ${table}`, async () => {
        await openTable(page, table);
        await expect(dataRows(page).first()).toBeVisible({ timeout: 10_000 });
        expect(await dataRows(page).count()).toBeGreaterThan(0);
        // No "Unable to find queryField" / introspection error surfaced.
        await expect(page.getByText(/Unable to find queryField|Cannot query field/i)).toHaveCount(0);
      });
    }
  });
}
