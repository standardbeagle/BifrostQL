// @vitest-environment jsdom
import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it } from 'vitest';
import { DbaSectionView, DbaUnavailableCard } from './DbaUnavailableCard';
import type { DbaSection, DbaUnavailable } from './types';

const permission: DbaUnavailable = {
  code: 'permission',
  sentence: 'Your login cannot read server-level statistics.',
  remedy: 'GRANT VIEW SERVER STATE TO <your login>;',
  feature: 'topQueries',
};

afterEach(cleanup);

describe('DbaUnavailableCard', () => {
  it('shows the sentence and the remedy as a note, never an alert', () => {
    render(<DbaUnavailableCard reason={permission} title="Top queries" />);
    const card = screen.getByRole('note', { name: 'Top queries' });
    expect(card.textContent).toContain(permission.sentence);
    expect(card.querySelector('code')?.textContent).toBe(permission.remedy);
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('leaves out the remedy block when there is none', () => {
    render(<DbaUnavailableCard reason={{ ...permission, code: 'notImplemented', remedy: null }} />);
    const card = screen.getByRole('note');
    expect(card.querySelector('code')).toBeNull();
    expect(card.textContent).toContain('Not available yet');
  });
});

describe('DbaSectionView', () => {
  it('renders data for an ok section and the card for an unavailable one', () => {
    const ok: DbaSection<number> = { status: 'ok', data: 3, unavailable: null, partial: [] };
    const missing: DbaSection<number> = { status: 'unavailable', data: null, unavailable: permission, partial: [] };
    render(
      <>
        <DbaSectionView section={ok}>{(n) => <p>count {n}</p>}</DbaSectionView>
        <DbaSectionView section={missing} title="Waits">{(n) => <p>never {n}</p>}</DbaSectionView>
      </>,
    );
    expect(screen.getByText('count 3')).toBeTruthy();
    expect(screen.queryByText(/never/)).toBeNull();
    expect(screen.getByRole('note', { name: 'Waits' })).toBeTruthy();
  });

  it('lists what a partial section is missing beside its data', () => {
    const partial: DbaSection<number> = { status: 'partial', data: 1, unavailable: null, partial: [permission] };
    render(<DbaSectionView section={partial}>{() => <p>data</p>}</DbaSectionView>);
    expect(screen.getByRole('list', { name: 'Parts not shown' }).textContent).toContain(permission.sentence);
    expect(screen.getByText('data')).toBeTruthy();
  });
});
