// Fakes the hook models need that jsdom lacks. A fake's live instances are its own count, which the
// drivers add to the kit's `leaks`.
import type { Kit } from '../../../../tools/statewalk-react-hooks/src/index.ts';

/** A ResizeObserver the scenario fires. `live()` counts instances still observing something. */
export function installResizeObserver(kit: Kit) {
  const all = new Set<{ targets: number; callback: () => void }>();
  class FakeResizeObserver {
    private readonly entry: { targets: number; callback: () => void };
    constructor(callback: () => void) {
      this.entry = { targets: 0, callback };
      all.add(this.entry);
    }
    observe() {
      this.entry.targets++;
    }
    unobserve() {
      this.entry.targets = Math.max(0, this.entry.targets - 1);
    }
    disconnect() {
      this.entry.targets = 0;
    }
  }
  kit.stub(globalThis as unknown as Record<string, unknown>, 'ResizeObserver', FakeResizeObserver);
  return {
    live: () => [...all].filter((e) => e.targets > 0).length,
    fire: () => {
      for (const e of all) if (e.targets > 0) e.callback();
    },
  };
}

/** requestAnimationFrame on the fake clock, when jsdom has none: a frame is a 16 ms timer. */
export function installAnimationFrames(kit: Kit) {
  if (typeof globalThis.requestAnimationFrame === 'function') return;
  kit.stub(globalThis as unknown as Record<string, unknown>, 'requestAnimationFrame', (fn: FrameRequestCallback) => setTimeout(() => fn(performance.now()), 16) as unknown as number);
  kit.stub(globalThis as unknown as Record<string, unknown>, 'cancelAnimationFrame', (id: number) => clearTimeout(id as unknown as ReturnType<typeof setTimeout>));
}

/** An element attached to the document. Call `freshDocument()` first in each scenario's setup. */
export function element<K extends keyof HTMLElementTagNameMap>(tag: K, html = ''): HTMLElementTagNameMap[K] {
  const el = document.createElement(tag);
  el.innerHTML = html;
  document.body.appendChild(el);
  return el;
}

/** Empties the document between scenarios. */
export function freshDocument(): void {
  document.body.innerHTML = '';
}

import { spawnSync } from 'node:child_process';
import { test } from 'vitest';
import { hookModel } from '../../../../tools/statewalk-react-hooks/src/index.ts';

/** statewalk runs the models. A developer's machine without it skips them by name; in CI they run
 *  regardless, so a job that lacks statewalk fails. */
export const statewalkAvailable = (() => {
  const cmd = process.env.STATEWALK ?? 'statewalk';
  return spawnSync(cmd, ['--version'], { shell: true, stdio: 'ignore' }).status === 0;
})();

export const modelTest: typeof hookModel = statewalkAvailable || process.env.CI
  ? hookModel
  : (_spec, opts) => test.skip(`${opts.name ?? opts.model} (statewalk is not installed: model not run)`, () => {});
