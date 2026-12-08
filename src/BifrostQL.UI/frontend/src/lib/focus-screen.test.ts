// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { focusScreen } from './focus-screen';

describe('focusScreen', () => {
  let stop: (() => void) | null = null;
  afterEach(() => {
    stop?.();
    stop = null;
    document.body.innerHTML = '';
    vi.useRealTimers();
  });

  it('focuses the main region when focus was left on <body>', async () => {
    document.body.innerHTML = '<main><h1>Connect</h1></main>';
    stop = focusScreen();
    await vi.waitFor(() => expect(document.activeElement?.tagName).toBe('MAIN'));
    expect(document.querySelector('main')!.getAttribute('tabindex')).toBe('-1');
  });

  it('prefers the editor main and waits for it to mount', async () => {
    document.body.innerHTML = '<div id="root"></div>';
    stop = focusScreen();
    setTimeout(() => {
      document.getElementById('root')!.innerHTML = '<main id="edit-db-main" tabindex="-1"></main>';
    }, 50);
    await vi.waitFor(() => expect(document.activeElement?.id).toBe('edit-db-main'));
  });

  // A cold server takes seconds to answer the schema query, and the editor
  // mounts its main only after it. focusScreen gave up after 60 frames (about
  // a second), so a slow schema left focus on <body>.
  it('waits for a main that mounts after more than a second', async () => {
    document.body.innerHTML = '<div id="root"></div>';
    stop = focusScreen();
    setTimeout(() => {
      document.getElementById('root')!.innerHTML = '<main id="edit-db-main" tabindex="-1"></main>';
    }, 1500);
    await vi.waitFor(() => expect(document.activeElement?.id).toBe('edit-db-main'), { timeout: 3000 });
  });

  it('moves on to the main that replaces the one it focused', async () => {
    document.body.innerHTML = '<div id="root"><main id="reconnecting" tabindex="-1"></main></div>';
    stop = focusScreen();
    await vi.waitFor(() => expect(document.activeElement?.id).toBe('reconnecting'));
    document.getElementById('root')!.innerHTML = '';
    setTimeout(() => {
      document.getElementById('root')!.innerHTML = '<main id="edit-db-main" tabindex="-1"></main>';
    }, 50);
    await vi.waitFor(() => expect(document.activeElement?.id).toBe('edit-db-main'));
  });

  it('stops once the user clicks, so a later main does not take focus', async () => {
    document.body.innerHTML = '<div id="root"></div>';
    stop = focusScreen();
    document.body.dispatchEvent(new Event('pointerdown', { bubbles: true }));
    document.getElementById('root')!.innerHTML = '<main id="edit-db-main" tabindex="-1"></main>';
    await new Promise((r) => setTimeout(r, 100));
    expect(document.activeElement).toBe(document.body);
  });

  it('stops when cancelled', async () => {
    document.body.innerHTML = '<div id="root"></div>';
    focusScreen()();
    document.getElementById('root')!.innerHTML = '<main id="edit-db-main" tabindex="-1"></main>';
    await new Promise((r) => setTimeout(r, 100));
    expect(document.activeElement).toBe(document.body);
  });

  it('leaves focus alone when something already has it', async () => {
    document.body.innerHTML = '<main></main><button>Here</button>';
    const button = document.querySelector('button')!;
    button.focus();
    stop = focusScreen();
    await new Promise((r) => setTimeout(r, 50));
    expect(document.activeElement).toBe(button);
  });
});
