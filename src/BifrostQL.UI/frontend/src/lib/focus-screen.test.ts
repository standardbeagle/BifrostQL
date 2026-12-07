// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { focusScreen } from './focus-screen';

describe('focusScreen', () => {
  afterEach(() => {
    document.body.innerHTML = '';
    vi.useRealTimers();
  });

  it('focuses the main region when focus was left on <body>', async () => {
    document.body.innerHTML = '<main><h1>Connect</h1></main>';
    focusScreen();
    await vi.waitFor(() => expect(document.activeElement?.tagName).toBe('MAIN'));
    expect(document.querySelector('main')!.getAttribute('tabindex')).toBe('-1');
  });

  it('prefers the editor main and waits for it to mount', async () => {
    document.body.innerHTML = '<div id="root"></div>';
    focusScreen();
    setTimeout(() => {
      document.getElementById('root')!.innerHTML = '<main id="edit-db-main" tabindex="-1"></main>';
    }, 50);
    await vi.waitFor(() => expect(document.activeElement?.id).toBe('edit-db-main'));
  });

  it('leaves focus alone when something already has it', async () => {
    document.body.innerHTML = '<main></main><button>Here</button>';
    const button = document.querySelector('button')!;
    button.focus();
    focusScreen();
    await new Promise((r) => setTimeout(r, 50));
    expect(document.activeElement).toBe(button);
  });
});
