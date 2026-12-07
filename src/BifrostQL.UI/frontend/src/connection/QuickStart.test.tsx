// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { QuickStart, QUICKSTART_SCHEMAS } from './QuickStart';
import connectionCss from './connection.css?raw';

afterEach(cleanup);

// The host's embedded quickstart resources: <id>.sql plus <id>-seed-<size>.sql.
// Lazy glob: only the file names are read, not the seed contents.
const files = Object.keys(import.meta.glob('../../../Schemas/*.sql')).map((key) => key.slice(key.lastIndexOf('/') + 1));

function renderPicker(onLaunch = vi.fn()) {
  render(<QuickStart onLaunch={onLaunch} onBack={() => {}} isLaunching={false} launchProgress="" />);
  return onLaunch;
}

const card = (name: string) => screen.getByRole('button', { name: new RegExp(name) });
const fullRadio = () => screen.getByRole('radio', { name: /Full dataset/ }) as HTMLInputElement;
const sampleRadio = () => screen.getByRole('radio', { name: /Sample data/ }) as HTMLInputElement;

describe('QuickStart templates', () => {
  it('offers exactly the templates and seed sizes the host ships', () => {
    expect(files).toContain('blog.sql');
    const ddl = files.filter((f) => f.endsWith('.sql') && !f.includes('-seed-')).map((f) => f.slice(0, -4)).sort();
    expect(QUICKSTART_SCHEMAS.map((s) => s.id).sort()).toEqual(ddl);
    for (const schema of QUICKSTART_SCHEMAS) {
      const shipped = (['sample', 'full'] as const).filter((size) => files.includes(`${schema.id}-seed-${size}.sql`));
      expect([...schema.sizes], schema.id).toEqual(shipped);
    }
  });

  it('never launches a full dataset for a sample-only template', () => {
    const onLaunch = renderPicker();
    fireEvent.click(fullRadio());
    expect(fullRadio().checked).toBe(true);

    fireEvent.click(card('Org Model'));
    fireEvent.click(screen.getByRole('button', { name: 'Launch' }));

    expect(fullRadio().disabled).toBe(true);
    expect(sampleRadio().checked).toBe(true);
    expect(onLaunch).toHaveBeenCalledWith('org-model', 'sample');
  });

  it('keeps the full dataset for a template that ships one', () => {
    // Control: the fallback is per template, not a blanket downgrade.
    const onLaunch = renderPicker();
    fireEvent.click(fullRadio());

    fireEvent.click(card('Blog'));
    fireEvent.click(screen.getByRole('button', { name: 'Launch' }));

    expect(fullRadio().disabled).toBe(false);
    expect(onLaunch).toHaveBeenCalledWith('blog', 'full');
  });
});

/**
 * With nothing selected the Blog card looked selected: hover lit the same
 * gradient strip as selection and the focus ring was the selection's accent, and
 * the disabled Launch button gave no hint why.
 */
describe('QuickStart selection state', () => {
  const badges = () => Array.from(document.querySelectorAll('.quickstart-card__selected'));

  it('marks only the chosen card as selected, in text', () => {
    renderPicker();
    expect(badges()).toHaveLength(0);

    fireEvent.click(card('CRM'));

    expect(badges()).toHaveLength(1);
    expect(card('CRM').contains(badges()[0])).toBe(true);
    expect(badges()[0].textContent).toContain('Selected');
  });

  it('says why Launch is disabled until a template is chosen', () => {
    renderPicker();
    const launch = screen.getByRole('button', { name: 'Launch' }) as HTMLButtonElement;

    expect(launch.disabled).toBe(true);
    const hint = document.getElementById(launch.getAttribute('aria-describedby') ?? '');
    expect(hint?.textContent).toBe('Choose a template above to launch it.');

    fireEvent.click(card('Blog'));
    expect(launch.disabled).toBe(false);
    expect(launch.getAttribute('aria-describedby')).toBeNull();
  });

  it('keeps hover and focus distinct from selection', () => {
    // Selection's top strip is ::before; hover used to light it too, and the focus
    // ring used the selection border's accent colour.
    const rules = connectionCss.replace(/\/\*[\s\S]*?\*\//g, '');
    expect(rules).not.toMatch(/\.quickstart-card:hover[^{]*::before\s*\{/);
    expect(rules).toMatch(/\.quickstart-card--selected::before\s*\{/);
    const focus = /\.quickstart-card:focus-visible\s*\{([^}]*)\}/.exec(rules)?.[1] ?? '';
    expect(focus).toMatch(/outline:/);
    expect(focus).not.toMatch(/--accent-action/);
  });
});
