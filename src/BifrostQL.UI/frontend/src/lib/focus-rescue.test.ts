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

  // A remount (profile switch, transport toggle) removes the editor with its
  // region, and the new one mounts only after the schema loads: the rescue
  // gave up at the removal and left focus on <body>.
  it('waits for a fallback region that mounts after the focused element is gone', async () => {
    document.body.innerHTML = '<div id="editor"><main tabindex="-1" data-dialog-focus-fallback><button>Cell</button></main></div>';
    uninstall = installFocusRescue();
    document.querySelector('button')!.focus();
    document.getElementById('editor')!.innerHTML = '<p>Loading schema...</p>';
    await flush();
    expect(document.activeElement).toBe(document.body);
    document.getElementById('editor')!.innerHTML = '<main tabindex="-1" data-dialog-focus-fallback aria-label="Editor"></main>';
    await flush();
    expect(document.activeElement?.getAttribute('aria-label')).toBe('Editor');
  });

  it('drops a pending rescue once the user clicks', async () => {
    document.body.innerHTML = '<div id="editor"><main tabindex="-1" data-dialog-focus-fallback><button>Cell</button></main></div>';
    uninstall = installFocusRescue();
    document.querySelector('button')!.focus();
    document.getElementById('editor')!.innerHTML = '<p>Loading schema...</p>';
    await flush();
    document.body.dispatchEvent(new Event('pointerdown', { bubbles: true }));
    document.getElementById('editor')!.innerHTML = '<main tabindex="-1" data-dialog-focus-fallback></main>';
    await flush();
    expect(document.activeElement).toBe(document.body);
  });
});
