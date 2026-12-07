import { describe, expect, it } from "vitest";

// The desktop UI is permanently dark (app.css: `color-scheme: dark`). A pane that
// paints a light surface, or reads a custom property nobody defines (so its light
// fallback wins), shows light text on white: the query builder's table cards and
// the form builder's preview were unreadable that way. These facts scan the app's
// own sources, so a new pane is held to the palette without a per-pane test.
const raw = import.meta.glob(["./**/*.{ts,tsx,css}", "!./**/*.test.{ts,tsx}", "!./**/*.stories.tsx"], {
  query: "?raw",
  import: "default",
  eager: true,
}) as Record<string, string>;

// Comments name tokens in prose ("var(--ui-*)"), so the facts read code only:
// block comments go, and so do whole-line `//` comments (a `//` after code may be
// inside a string, such as a URL, and is kept).
const code = Object.fromEntries(
  Object.entries(raw).map(([file, text]) => [file, text.replace(/\/\*[\s\S]*?\*\//g, "").replace(/^\s*\/\/.*$/gm, "")]),
);

// Custom properties set by something other than this app's stylesheets.
const EXTERNAL = new Set([
  "--font-mono", // optional font override, monospace fallback
  "--radius-md", // optional radius override, 6px fallback
  "--prismatic-blue", // decorative gradient stops with fixed fallbacks
  "--prismatic-cyan",
]);

// The ERD canvas and its SVG export are a deliberately light drawing (dark text
// on white nodes), so their surfaces are exempt from the light-surface fact.
const LIGHT_BY_DESIGN = /^\.\/erd\//;

function defined(): Set<string> {
  const out = new Set<string>();
  for (const text of Object.values(code)) {
    for (const m of text.matchAll(/["']?(--[\w-]+)["']?\s*:/g)) out.add(m[1]);
  }
  return out;
}

describe("desktop UI theme tokens", () => {
  it("reads only custom properties the app defines", () => {
    const known = defined();
    const undefinedUses: string[] = [];
    for (const [file, text] of Object.entries(code)) {
      for (const m of text.matchAll(/var\(\s*(--[\w-]+)/g)) {
        if (!known.has(m[1]) && !EXTERNAL.has(m[1])) undefinedUses.push(`${file}: ${m[1]}`);
      }
    }
    expect(undefinedUses).toEqual([]);
  });

  it("paints no light surface under the dark palette", () => {
    const light = /background(?:-color|Color)?\s*:\s*["']?(?:#fff\b|#ffffff\b|#f3f4f6|#f8fafc|#f9fafb|#f1f5f9|white\b)/gi;
    const hits: string[] = [];
    for (const [file, text] of Object.entries(code)) {
      if (LIGHT_BY_DESIGN.test(file)) continue;
      for (const m of text.matchAll(light)) hits.push(`${file}: ${m[0]}`);
    }
    expect(hits).toEqual([]);
  });

  it("exempts only names and files that still carry what the exemption is for", () => {
    // Controls: each allowlisted custom property is still read somewhere, and the
    // light-surface pattern still matches inside the exempt ERD files, so neither
    // allowlist can go stale into a blanket pass.
    const all = Object.values(code).join("\n");
    for (const name of EXTERNAL) expect(all, name).toContain(`var(${name}`);
    const light = /background(?:-color|Color)?\s*:\s*["']?(?:#fff\b|#ffffff\b)/gi;
    const erdHits = Object.entries(code)
      .filter(([file]) => LIGHT_BY_DESIGN.test(file))
      .reduce((n, [, text]) => n + [...text.matchAll(light)].length, 0);
    expect(erdHits).toBeGreaterThan(0);
  });

  it("scans the panes the facts are about", () => {
    // Control: the glob reaches the builder panes, so an empty hit list is not vacuous.
    expect(Object.keys(code)).toEqual(
      expect.arrayContaining(["./designer/DesignCanvas.tsx", "./forms/FormBuilderPane.tsx", "./app.css"]),
    );
  });
});
