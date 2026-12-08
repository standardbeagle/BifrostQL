import { describe, it, expect } from 'vitest';
import { render, screen } from '@testing-library/react';
import { Button, DISABLED_DIM, DISABLED_FILL } from './button';

// A disabled Add kept its blue fill and only its label dimmed (opacity on the
// whole button), so it read as enabled. jsdom does not apply Tailwind, so this
// pins the class contract; the E2E read-only spec checks the painted colour.
describe('a button that does nothing', () => {
  const fills = ['default', 'destructive'] as const;

  it.each(fills)('%s variant: disabled and aria-disabled swap the fill for the muted surface', (variant) => {
    render(<>
      <Button variant={variant} disabled>Off</Button>
      <Button variant={variant} aria-disabled="true">Refused</Button>
    </>);
    for (const name of ['Off', 'Refused']) {
      const classes = screen.getByRole('button', { name }).className.split(/\s+/);
      for (const token of ['disabled:bg-muted', 'disabled:text-muted-foreground', 'aria-disabled:bg-muted', 'aria-disabled:text-muted-foreground', 'aria-disabled:hover:bg-muted']) {
        expect(classes, `${variant} ${name}`).toContain(token);
      }
    }
  });

  it.each(['default', 'destructive', 'outline', 'secondary', 'ghost', 'link'] as const)('%s variant dims when disabled or aria-disabled', (variant) => {
    render(<Button variant={variant}>Any</Button>);
    const classes = screen.getByRole('button', { name: 'Any' }).className.split(/\s+/);
    for (const token of DISABLED_DIM.split(' ')) expect(classes).toContain(token);
  });

  it('keeps the disabled look in the button, not a per-caller opacity class', () => {
    // Callers once each added `opacity-50 cursor-not-allowed` to an aria-disabled
    // Button, which dimmed the label and left the fill.
    const sources = import.meta.glob(['../../**/*.tsx', '!../../**/*.test.tsx', '!../../**/*.stories.tsx'], { eager: true, query: '?raw', import: 'default' }) as Record<string, string>;
    expect(Object.keys(sources).length).toBeGreaterThan(20);
    const offenders = Object.entries(sources).filter(([, source]) => /opacity-50 cursor-not-allowed/.test(source)).map(([file]) => file);
    expect(offenders).toEqual([]);
    expect(DISABLED_FILL).toContain('aria-disabled:bg-muted');
  });
});
