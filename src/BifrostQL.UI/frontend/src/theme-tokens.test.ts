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

// The ERD's SVG export is a deliberately light drawing (dark text on white
// nodes, for pasting into documents), so its file may carry colour literals.
// The ERD canvas itself follows the dark palette (UI-038).
const LIGHT_BY_DESIGN = /^\.\/erd\/ErdPane\.tsx$/;

/** `@media print { ... }` blocks: a printed report is on white paper by design. */
function printBlocks(text: string): string[] {
  const out: string[] = [];
  for (const m of text.matchAll(/@media\s+print\s*\{/g)) {
    let depth = 1;
    let end = m.index! + m[0].length;
    for (; end < text.length && depth > 0; end++) {
      if (text[end] === "{") depth++;
      else if (text[end] === "}") depth--;
    }
    out.push(text.slice(m.index!, end));
  }
  return out;
}

/** The text with its print blocks removed. */
function screenOnly(text: string): string {
  return printBlocks(text).reduce((t, block) => t.replace(block, ""), text);
}

// A hex colour (#rgb, #rrggbb, #rrggbbaa) or an rgb()/rgba()/hsl() call.
// Not an HTML entity (&#9881;) and not a short number ("Customer #8").
const COLOUR_LITERAL = /(?<![&\w])#(?:[0-9a-f]{8}|[0-9a-f]{6}|[0-9a-f]{3})\b|\b(?:rgba?|hsla?)\(/gi;

// A background declaration in CSS or a React style object, and its value.
const BACKGROUND = /background(?:-color|Color)?\s*:\s*["']?([^;"'}\n]+)/gi;

/** True when a background value starts with an opaque-ish light colour. */
function isLightSurface(value: string): boolean {
  const v = value.trim().toLowerCase();
  if (/^white\b/.test(v)) return true;
  let rgb: number[] | null = null;
  let alpha = 1;
  const hex = /^#([0-9a-f]{3,8})\b/.exec(v);
  if (hex) {
    const h = hex[1].length <= 4 ? [...hex[1]].map((c) => c + c).join("") : hex[1];
    rgb = [0, 2, 4].map((i) => parseInt(h.slice(i, i + 2), 16));
    if (h.length === 8) alpha = parseInt(h.slice(6, 8), 16) / 255;
  }
  const fn = /^rgba?\(\s*([\d.]+)[\s,]+([\d.]+)[\s,]+([\d.]+)(?:[\s,/]+([\d.]+%?))?/.exec(v);
  if (fn) {
    rgb = [fn[1], fn[2], fn[3]].map(Number);
    if (fn[4]) alpha = fn[4].endsWith("%") ? parseFloat(fn[4]) / 100 : Number(fn[4]);
  }
  if (!rgb || alpha < 0.5) return false;
  const [r, g, b] = rgb.map((c) => {
    const s = c / 255;
    return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b > 0.4;
}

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
    // By luminance, not a list of known light hexes: the list missed #fffbeb,
    // #fef2f2, #eff6ff and #fef3c7, so the query builder's notices, its saved-query
    // highlight and About's version warning painted near-white boxes.
    const hits: string[] = [];
    for (const [file, text] of Object.entries(code)) {
      for (const m of screenOnly(text).matchAll(BACKGROUND)) {
        if (isLightSurface(m[1])) hits.push(`${file}: ${m[0]}`);
      }
    }
    expect(hits).toEqual([]);
  });

  it("takes colours from tokens in component code", () => {
    // A literal in a style object cannot follow the palette (or a future theme):
    // #b91c1c error text was dark red on the dark page. Stylesheets define the
    // tokens; components read them with var(--token).
    const hits: string[] = [];
    for (const [file, text] of Object.entries(code)) {
      if (!/\.tsx?$/.test(file) || LIGHT_BY_DESIGN.test(file)) continue;
      for (const m of text.matchAll(COLOUR_LITERAL)) hits.push(`${file}: ${m[0]}`);
    }
    expect(hits).toEqual([]);
  });

  it("exempts only names and files that still carry what the exemption is for", () => {
    // Controls: each allowlisted custom property is still read somewhere, the
    // exempt ERD export still carries colour literals, and the exempt print
    // blocks still paint a light surface, so no allowlist can go stale into a
    // blanket pass.
    const all = Object.values(code).join("\n");
    for (const name of EXTERNAL) expect(all, name).toContain(`var(${name}`);
    const erdLiterals = Object.entries(code)
      .filter(([file]) => LIGHT_BY_DESIGN.test(file))
      .reduce((n, [, text]) => n + [...text.matchAll(COLOUR_LITERAL)].length, 0);
    expect(erdLiterals).toBeGreaterThan(0);
    const printLight = Object.values(code)
      .flatMap(printBlocks)
      .flatMap((block) => [...block.matchAll(BACKGROUND)])
      .filter((m) => isLightSurface(m[1]));
    expect(printLight.length).toBeGreaterThan(0);
    // printBlocks spans nested braces, so a rule after the block is still screened.
    expect(screenOnly("@media print { a { background: #fff; } } b { background: #fff; }")).toContain("b { background: #fff; }");
    expect(screenOnly("@media print { a { background: #fff; } } b { color: red; }")).not.toContain("#fff");
  });

  it("tells light surfaces and colour literals from dark ones and from prose", () => {
    // Controls for both detectors, so an empty hit list is not a blind one.
    for (const light of ["#fff", "#fffbeb", "#fef2f2", "#eff6ff", "#fef3c7", "white", "rgba(255, 255, 255, 0.9)", "#ffffffcc"]) {
      expect(isLightSurface(light), light).toBe(true);
    }
    for (const dark of ["#0f172a", "var(--ui-card)", "rgba(255, 255, 255, 0.02)", "rgba(239, 68, 68, 0.12)", "transparent", "#1e293b"]) {
      expect(isLightSurface(dark), dark).toBe(false);
    }
    const literals = (s: string) => [...s.matchAll(COLOUR_LITERAL)].map((m) => m[0]);
    expect(literals(`{ color: "#b91c1c", border: "1px solid #fde68a", boxShadow: "0 0 4px rgba(0,0,0,.3)" }`)).toEqual(["#b91c1c", "#fde68a", "rgba("]);
    expect(literals(`<div>&#9881;</div> {"Customer #8"} `)).toEqual([]);
  });

  it("scans the panes the facts are about", () => {
    // Control: the glob reaches the builder panes, so an empty hit list is not vacuous.
    expect(Object.keys(code)).toEqual(
      expect.arrayContaining(["./designer/DesignCanvas.tsx", "./forms/FormBuilderPane.tsx", "./app.css"]),
    );
  });
});
