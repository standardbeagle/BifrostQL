// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import fs from 'node:fs';
import path from 'node:path';
import { QuickStart, QUICKSTART_SCHEMAS } from './QuickStart';

afterEach(cleanup);

// The host's embedded quickstart resources: <id>.sql plus <id>-seed-<size>.sql.
const schemaDir = path.resolve(__dirname, '../../../Schemas');
const files = fs.readdirSync(schemaDir);

function renderPicker(onLaunch = vi.fn()) {
  render(<QuickStart onLaunch={onLaunch} onBack={() => {}} isLaunching={false} launchProgress="" />);
  return onLaunch;
}

const card = (name: string) => screen.getByRole('button', { name: new RegExp(name) });
const fullRadio = () => screen.getByRole('radio', { name: /Full dataset/ }) as HTMLInputElement;
const sampleRadio = () => screen.getByRole('radio', { name: /Sample data/ }) as HTMLInputElement;

describe('QuickStart templates', () => {
  it('offers exactly the templates and seed sizes the host ships', () => {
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
