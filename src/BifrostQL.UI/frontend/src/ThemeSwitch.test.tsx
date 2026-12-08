// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { ThemeSwitch } from './ThemeSwitch';
import { THEME_STORAGE_KEY, themeStore } from './lib/theme';

beforeEach(() => {
  localStorage.clear();
  act(() => themeStore.setPreference('system'));
});
afterEach(() => {
  cleanup();
  act(() => themeStore.setPreference('system'));
  localStorage.clear();
});

const radios = () => screen.getAllByRole('radio');
const checked = () => screen.getByRole('radio', { checked: true });

describe('ThemeSwitch', () => {
  it('is a named radio group of System, Light and Dark, System chosen by default', () => {
    render(<ThemeSwitch />);
    expect(screen.getByRole('radiogroup', { name: 'Colour theme' })).toBeTruthy();
    expect(radios().map((r) => r.textContent)).toEqual(['System', 'Light', 'Dark']);
    expect(checked().textContent).toBe('System');
  });

  it('applies and saves a clicked choice', () => {
    render(<ThemeSwitch />);
    fireEvent.click(screen.getByRole('radio', { name: 'Light' }));
    expect(checked().textContent).toBe('Light');
    expect(document.documentElement.classList.contains('light')).toBe(true);
    expect(document.documentElement.classList.contains('dark')).toBe(false);
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBe('light');
    fireEvent.click(screen.getByRole('radio', { name: 'Dark' }));
    expect(document.documentElement.classList.contains('dark')).toBe(true);
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBe('dark');
  });

  it('is one Tab stop, on the checked option', () => {
    render(<ThemeSwitch />);
    expect(radios().map((r) => r.tabIndex)).toEqual([0, -1, -1]);
    fireEvent.click(screen.getByRole('radio', { name: 'Dark' }));
    expect(radios().map((r) => r.tabIndex)).toEqual([-1, -1, 0]);
  });

  it('moves and chooses with the arrow keys, wrapping, and with Home/End, keeping focus on the choice', () => {
    render(<ThemeSwitch />);
    checked().focus();
    fireEvent.keyDown(checked(), { key: 'ArrowRight' });
    expect(checked().textContent).toBe('Light');
    expect(document.activeElement).toBe(checked());
    fireEvent.keyDown(checked(), { key: 'ArrowDown' });
    expect(checked().textContent).toBe('Dark');
    fireEvent.keyDown(checked(), { key: 'ArrowRight' });
    expect(checked().textContent).toBe('System');
    fireEvent.keyDown(checked(), { key: 'ArrowLeft' });
    expect(checked().textContent).toBe('Dark');
    fireEvent.keyDown(checked(), { key: 'Home' });
    expect(checked().textContent).toBe('System');
    fireEvent.keyDown(checked(), { key: 'End' });
    expect(checked().textContent).toBe('Dark');
    expect(document.activeElement).toBe(checked());
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBe('dark');
  });

  it('leaves other keys to the page', () => {
    render(<ThemeSwitch />);
    const tab = new KeyboardEvent('keydown', { key: 'Tab', bubbles: true, cancelable: true });
    checked().dispatchEvent(tab);
    expect(tab.defaultPrevented).toBe(false);
    expect(checked().textContent).toBe('System');
  });

  it('shows a choice made elsewhere (one store for the whole app)', () => {
    render(<ThemeSwitch />);
    act(() => themeStore.setPreference('light'));
    expect(checked().textContent).toBe('Light');
  });
});
