import { describe, expect, it, vi } from 'vitest';
import { render } from '@testing-library/react';
import { useReportUnsavedEdits } from '../hooks/useUnsavedEdits';
import { FormRunnerHost } from './form-runner-host';

vi.mock('./form-runner', () => ({
  FormRunner: () => { useReportUnsavedEdits(true); return null; },
}));

describe('FormRunnerHost', () => {
  it('tells its host while the form holds unsaved values', () => {
    const onUnsavedChange = vi.fn();
    const view = render(<FormRunnerHost
      fetcher={{ query: vi.fn(async () => ({})) as never }}
      definition={{ table: 't', title: 'T', columns: 1, fields: [] }}
      onUnsavedChange={onUnsavedChange}
    />);
    expect(onUnsavedChange.mock.calls).toEqual([[true]]);
    view.unmount();
    expect(onUnsavedChange.mock.calls).toEqual([[true], [false]]);
  });
});
