// @vitest-environment jsdom
// A-15 / A-17: the one whole-number field refuses invalid text instead of
// converting it (Number("-1"), Math.floor("1.5"), "0" read as blank).
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { useState } from 'react';
import { IntegerInput, parseIntegerInRange } from './IntegerInput';

afterEach(cleanup);

describe('parseIntegerInRange', () => {
  it('takes a whole number in range and refuses everything else', () => {
    expect(parseIntegerInRange('3', 1, 10)).toBe(3);
    expect(parseIntegerInRange(' 10 ', 1, 10)).toBe(10);
    expect(parseIntegerInRange('0', 1)).toBeNull();
    expect(parseIntegerInRange('-1', 1)).toBeNull();
    expect(parseIntegerInRange('1.5', 1)).toBeNull();
    expect(parseIntegerInRange('11', 1, 10)).toBeNull();
    expect(parseIntegerInRange('', 1)).toBeNull();
    expect(parseIntegerInRange('1e3', 1)).toBeNull();
  });
});

function Host({ onValue, allowBlank = false }: { onValue: (n: number | null) => void; allowBlank?: boolean }) {
  const [value, setValue] = useState<number | null>(5);
  return <IntegerInput aria-label="Count" fieldName="Count" min={1} max={9} allowBlank={allowBlank} value={value} onValueChange={(n) => { setValue(n); onValue(n); }} />;
}

describe('IntegerInput', () => {
  it('never hands the caller refused text, and restores the last value on blur', () => {
    const onValue = vi.fn();
    render(<Host onValue={onValue} />);
    const input = screen.getByLabelText('Count') as HTMLInputElement;
    for (const bad of ['0', '-1', '1.5', '10', '']) fireEvent.change(input, { target: { value: bad } });
    expect(onValue).not.toHaveBeenCalled();
    expect(screen.getByRole('alert').textContent).toBe('Count must be a whole number from 1 to 9. Keeping 5.');
    expect(input.getAttribute('aria-describedby')).toBe(screen.getByRole('alert').id);
    fireEvent.blur(input);
    expect(input.value).toBe('5');
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('hands a valid value over at once, and blank only when blank is allowed', () => {
    const onValue = vi.fn();
    render(<Host onValue={onValue} allowBlank />);
    const input = screen.getByLabelText('Count') as HTMLInputElement;
    fireEvent.change(input, { target: { value: '7' } });
    fireEvent.change(input, { target: { value: '' } });
    expect(onValue.mock.calls).toEqual([[7], [null]]);
    expect(input.getAttribute('aria-invalid')).toBeNull();
  });
});
