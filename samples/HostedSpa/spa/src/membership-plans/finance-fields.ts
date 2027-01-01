/**
 * The money columns: `membership_plans.price_cents`,
 * `dues_invoices.amount_cents` and `dues_payments.amount_cents`.
 *
 * `appsettings.json` puts one rule on them: writing
 * `dues_payments.amount_cents` requires the `dues.manage` permission
 * (`write-requires`). No rule restricts reading any of the three. The screens
 * nevertheless ask the server, column by column, so a deployment that adds a
 * rule needs no SPA change.
 */
import type { ServedTable } from '../common/rows';

/** The names among `names` that the server lets the caller read on `table`. */
export function readableFields(
  names: string[],
  table: Pick<ServedTable, 'readable'>,
): string[] {
  return names.filter((name) => table.readable(name));
}

/** Whether the caller may record a payment: it writes the amount. */
export function canRecordAmount(
  payments: Pick<ServedTable, 'can' | 'writable'>,
): boolean {
  return payments.can('create') && payments.writable('amount_cents');
}
