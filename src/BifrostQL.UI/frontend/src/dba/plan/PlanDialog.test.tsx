// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { installFlowMeasurement } from '../../erd/flow-test-env';
import { BridgeError } from '../../lib/native-bridge';
import type { DbaSection, DbaPlanResult } from '../types';
import { joinPlan, result, sqlitePlan } from './plan-fixtures.test-util';
import planCss from './plan.css?raw';
import { splitProblems } from '../../split-layout.testkit';

const plan = vi.fn();
vi.mock('../dba-bridge', () => ({ dbaPlan: (...args: unknown[]) => plan(...args) }));

const { PlanDialog, CONFIRM_EXECUTE_MESSAGE } = await import('./PlanDialog');

const ok = (r: DbaPlanResult): DbaSection<DbaPlanResult> => ({ status: 'ok', data: r, partial: [], unavailable: null });

beforeAll(() => { installFlowMeasurement(); });
// Braces: a function returned from beforeEach is run as its teardown, and mockReset returns the mock.
beforeEach(() => { plan.mockReset(); });
afterEach(cleanup);

describe('PlanDialog', () => {
  it('explains the statement and draws one keyboard-reachable button per operator', async () => {
    plan.mockResolvedValue(ok(result(sqlitePlan(), 'sqlite-eqp')));
    render(<PlanDialog target={{ statement: 'SELECT * FROM o WHERE customer_id = 1', mode: 'estimated' }} onClose={() => {}} />);

    const dialog = screen.getByRole('dialog', { name: 'Estimated plan' });
    await waitFor(() => expect(within(dialog).getAllByRole('button', { name: /SEARCH|SCAN|QUERY PLAN/ })).toHaveLength(3));
    expect(plan).toHaveBeenCalledWith({ statement: 'SELECT * FROM o WHERE customer_id = 1', mode: 'estimated' }, expect.anything());
    const search = within(dialog).getByRole('button', { name: /^SEARCH \(index\), on o \(ix_orders_customer\)/ });
    expect(search.tabIndex).not.toBe(-1);
    // Named by its own text, never an aria-label: axe label-content-name-mismatch (WCAG 2.5.3)
    // failed when the visible spans ran together differently from a separate label.
    for (const node of dialog.querySelectorAll('.dba-plan-node__button')) {
      expect(node.hasAttribute('aria-label'), node.textContent ?? '').toBe(false);
    }
    // Every piece it shows is inside its name.
    const name = search.querySelector('.bifrost-sr-only')?.textContent ?? '';
    let pieces = 0;
    for (const shown of search.querySelectorAll('[aria-hidden="true"]')) {
      const elements: Element[] = [shown, ...shown.querySelectorAll('span')];
      for (const text of elements.flatMap((e) => [...e.childNodes])) {
        if (text.nodeType === Node.TEXT_NODE && text.textContent?.trim()) { pieces++; expect(name).toContain(text.textContent.trim()); }
      }
    }
    expect(pieces).toBeGreaterThanOrEqual(2);
    expect(dialog.textContent).toContain('no cost model');
  });

  it('shows the selected operator, starting with the most costly, and switches on Enter/click', async () => {
    plan.mockResolvedValue(ok(result(joinPlan())));
    render(<PlanDialog target={{ planRef: 'mcp:x', title: 'Plan' }} onClose={() => {}} />);

    const side = await screen.findByRole('complementary', { name: 'Selected operator' });
    await waitFor(() => expect(within(side).getByRole('heading', { level: 4 }).textContent).toBe('Index Seek'));
    expect(side.textContent).toContain('more than 10 times');
    expect(plan).toHaveBeenCalledWith({ planRef: 'mcp:x' }, expect.anything());

    fireEvent.click(screen.getByRole('button', { name: /^Key Lookup/ }));
    expect(within(side).getByRole('heading', { level: 4 }).textContent).toBe('Key Lookup');
    expect(within(side).getByRole('list', { name: 'Warnings' }).textContent).toContain('Implicit conversion on total');
  });

  it('opens centred and draws a long plan at a readable size (H-17)', async () => {
    plan.mockResolvedValue(ok(result(joinPlan())));
    render(<PlanDialog target={{ statement: 'SELECT 1', mode: 'estimated' }} onClose={() => {}} />);
    await waitFor(() => expect(document.querySelector('.dba-plan-graph')?.getAttribute('data-laid-out')).toBe('true'));
    // jsdom measures every box at 220 x 90, so fitting the five operators would zoom to ~0.1.
    const transform = document.querySelector<HTMLElement>('.react-flow__viewport')!.style.transform;
    const zoom = Number(/scale\(([\d.]+)\)/.exec(transform)?.[1]);
    expect(zoom).toBeGreaterThanOrEqual(0.6);
    expect(planCss.replace(/\/\*[\s\S]*?\*\//g, '')).toMatch(/\.dba-plan-dialog\s*\{[^}]*margin:\s*auto/);
  });

  // At 375 px the dialog is 360 px wide and the operator detail kept a fixed
  // 300 px beside the plan, leaving the graph about 40 px. The body is a
  // .bifrost-split, which puts the detail under the plan below 640 px.
  it('puts the plan and the operator detail in the shared split, sized by the split variable', async () => {
    plan.mockResolvedValue(ok(result(joinPlan())));
    render(<PlanDialog target={{ planRef: 'mcp:x', title: 'Plan' }} onClose={() => {}} />);
    const side = await screen.findByRole('complementary', { name: 'Selected operator' });
    const main = screen.getByRole('tabpanel');
    expect(splitProblems(side.parentElement!, side, main)).toEqual([]);
    const css = planCss.replace(/\/\*[\s\S]*?\*\//g, '');
    expect(css).toMatch(/\.dba-plan__side\s*\{[^}]*--bifrost-split-size:\s*300px/);
    expect(css).not.toMatch(/\.dba-plan__side\s*\{[^}]*(?<![-\w])(width|flex|flex-shrink)\s*:/);
  });

  it('offers the operator list, icicle and raw text as tabs', async () => {
    plan.mockResolvedValue(ok(result(joinPlan())));
    render(<PlanDialog target={{ planRef: 'mcp:x' }} onClose={() => {}} />);
    await screen.findByRole('tab', { name: 'Operators' });

    fireEvent.click(screen.getByRole('tab', { name: 'Operators' }));
    const rows = within(screen.getByRole('table')).getAllByRole('row');
    expect(rows[1].textContent).toContain('Index Seek');
    expect(rows[1].textContent).toContain('60%');

    fireEvent.keyDown(screen.getByRole('tab', { name: 'Operators' }), { key: 'ArrowRight' });
    expect(screen.getByRole('group', { name: /Icicle/ })).toBeTruthy();

    fireEvent.click(screen.getByRole('tab', { name: 'Raw' }));
    expect(screen.getByRole('tabpanel').textContent).toBe('<ShowPlanXML/>');
  });

  it('asks before running a statement that changes data, then retries with the confirmation', async () => {
    plan.mockRejectedValueOnce(new BridgeError('error', CONFIRM_EXECUTE_MESSAGE));
    plan.mockResolvedValueOnce(ok(result(joinPlan())));
    render(<PlanDialog target={{ statement: 'UPDATE orders SET total = 1 WHERE id = 1', mode: 'actual' }} onClose={() => {}} />);

    const run = await screen.findByRole('button', { name: 'Run it in a rolled-back transaction' });
    expect(screen.getByRole('note', { name: 'Run the statement?' }).textContent).toContain('are not');
    expect(plan).toHaveBeenCalledTimes(1);
    fireEvent.click(run);

    await screen.findByRole('complementary', { name: 'Selected operator' });
    expect(plan).toHaveBeenLastCalledWith(
      { statement: 'UPDATE orders SET total = 1 WHERE id = 1', mode: 'actual', confirmExecute: true },
      expect.anything(),
    );
  });

  it('shows any other refusal as an error with Retry, and closes on Close', async () => {
    plan.mockRejectedValue(new BridgeError('error', 'Explain one statement at a time.'));
    const onClose = vi.fn();
    render(<PlanDialog target={{ statement: 'SELECT 1; SELECT 2', mode: 'estimated' }} onClose={onClose} />);

    expect((await screen.findByRole('alert')).textContent).toContain('Explain one statement at a time.');
    expect(screen.queryByRole('button', { name: 'Run it in a rolled-back transaction' })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Close' }));
    expect(onClose).toHaveBeenCalled();
  });

  it('shows the unavailable card when the engine cannot give a plan', async () => {
    plan.mockResolvedValue({
      status: 'unavailable',
      data: null,
      partial: [],
      unavailable: { code: 'notApplicable', sentence: 'SQLite does not report actual plans.', remedy: null, feature: 'actualPlans' },
    });
    render(<PlanDialog target={{ statement: 'SELECT 1', mode: 'actual' }} onClose={() => {}} />);
    expect((await screen.findByRole('note')).textContent).toContain('SQLite does not report actual plans.');
  });
});
