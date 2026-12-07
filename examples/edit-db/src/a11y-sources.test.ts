import { describe, expect, it } from "vitest";

// Accessibility facts that hold for every component, read off the sources so a
// new control is held to them without a per-component test. The browser-level
// guard is the axe pass in tests/BifrostQL.UI.E2E/tests/a11y.spec.ts; these catch
// the same mistakes at unit-test speed, and in screens the E2E pass doesn't open.
const raw = import.meta.glob(["./**/*.tsx", "!./**/*.test.tsx", "!./**/*.stories.tsx", "!./stories/**"], {
  query: "?raw",
  import: "default",
  eager: true,
}) as Record<string, string>;

// Strip comments so prose naming an attribute doesn't count. String literals are
// walked so a `//` inside one (a URL) is kept.
function stripComments(text: string): string {
  let out = "";
  let i = 0;
  while (i < text.length) {
    const c = text[i];
    const n = text[i + 1];
    if (c === "/" && n === "*") {
      const end = text.indexOf("*/", i + 2);
      i = end < 0 ? text.length : end + 2;
      continue;
    }
    if (c === "/" && n === "/") {
      const end = text.indexOf("\n", i);
      i = end < 0 ? text.length : end;
      continue;
    }
    if (c === '"' || c === "'" || c === "`") {
      let j = i + 1;
      while (j < text.length && text[j] !== c) j += text[j] === "\\" ? 2 : 1;
      out += text.slice(i, j + 1);
      i = j + 1;
      continue;
    }
    out += c;
    i++;
  }
  return out;
}

const code = Object.fromEntries(Object.entries(raw).map(([f, t]) => [f, stripComments(t)]));

describe("edit-db accessibility source facts", () => {
  it("every resize separator comes from usePanelSize's separatorProps", () => {
    // A hand-written role="separator" that is focusable needs aria-valuenow,
    // valuemin and valuemax (axe aria-required-attr, critical); the hook's
    // separatorProps carry them, so handles must spread it instead.
    const offenders: string[] = [];
    let spreads = 0;
    for (const [file, text] of Object.entries(code)) {
      if (/role\s*=\s*\{?\s*["']separator["']/.test(text)) offenders.push(file);
      spreads += (text.match(/\.separatorProps\}/g) ?? []).length;
    }
    expect(offenders).toEqual([]);
    expect(spreads).toBeGreaterThan(0);
  });
});
