// @vitest-environment jsdom
import { afterEach, describe, expect, it } from 'vitest';
import { installFocusRescue } from './focus-rescue';

// A confirmed delete removes the button that opened the dialog after the
// dialog has already returned focus to it, so focus fell to <body> (UI-055).
describe('installFocusRescue', () => {
  let uninstall: (() => void) | null = null;
  afterEach(() => {
    uninstall?.();
    uninstall = null;
    document.body.innerHTML = '';
  });

  const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

  it('moves focus to the visible pane region when the focused element is removed', async () => {
    document.body.innerHTML = `
      <div hidden><main tabindex="-1" data-dialog-focus-fallback aria-label="Hidden pane"></main></div>
      <main tabindex="-1" data-dialog-focus-fallback aria-label="Reports"><button>Delete report</button></main>`;
    uninstall = installFocusRescue();
    const button = document.querySelector('button')!;
    button.focus();
    button.remove();
    await flush();
    expect(document.activeElement?.getAttribute('aria-label')).toBe('Reports');
  });

  it('leaves focus alone when something else already took it', async () => {
    document.body.innerHTML = `
      <main tabindex="-1" data-dialog-focus-fallback><button>Delete report</button><input aria-label="Name" /></main>`;
    uninstall = installFocusRescue();
    const button = document.querySelector('button')!;
    button.focus();
    const input = document.querySelector('input')!;
    input.focus();
    button.remove();
    await flush();
    expect(document.activeElement).toBe(input);
  });
});
