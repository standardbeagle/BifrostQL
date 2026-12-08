import { describe, expect, it } from "vitest";

// The desktop UI has a dark and a light theme on one set of tokens (app.css:
// `:root` is dark, `:root.light` is light). A pane that paints a literal colour
// is right in at most one of them: a light surface showed light text on white in
// the dark theme (the query builder's table cards, the form builder's preview),
// and a literal dark surface does the same in the light theme. A pane that reads
// a custom property nobody defines gets its fallback in both. These facts scan the
// app's own sources, so a new pane is held to the palette without a per-pane test.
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
]);

// The ERD's exported image is a standalone file read outside the app, so its
// palettes (ERD_EXPORT_PALETTES, one per theme) are literal colours. The ERD
// canvas itself reads the tokens (UI-038).
const EXPORT_PALETTE_FILE = /^\.\/erd\/ErdPane\.tsx$/;

/** Blocks opened by `opener` (a regex ending in `{`), braces matched. */
function blocks(text: string, opener: RegExp): string[] {
  const out: string[] = [];
  for (const m of text.matchAll(opener)) {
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

/** `@media print { ... }` blocks: a printed report is on white paper by design. */
function printBlocks(text: string): string[] {
  return blocks(text, /@media\s+print\s*\{/g);
}

/** The text with its print blocks removed. */
function screenOnly(text: string): string {
  return printBlocks(text).reduce((t, block) => t.replace(block, ""), text);
}

/** The screen palettes: `:root { ... }` (dark) or `:root.light { ... }`; print overrides are not a theme. */
function rootBlocks(text: string, selector: ":root" | ":root.light"): string[] {
  return blocks(screenOnly(text), selector === ":root" ? /(?<![\w.-]):root\s*\{/g : /(?<![\w.-]):root\.light\s*\{/g);
}

/** A stylesheet's screen rules outside the two palettes. */
function outsidePalette(text: string): string {
  const palettes = [...rootBlocks(text, ":root"), ...rootBlocks(text, ":root.light")];
  return palettes.reduce((t, block) => t.replace(block, ""), screenOnly(text));
}

// A hex colour (#rgb, #rrggbb, #rrggbbaa) or an rgb()/rgba()/hsl() call.
// Not an HTML entity (&#9881;) and not a short number ("Customer #8").
const COLOUR_LITERAL = /(?<![&\w])#(?:[0-9a-f]{8}|[0-9a-f]{6}|[0-9a-f]{3})\b|\b(?:rgba?|hsla?)\(/gi;

// A colour keyword as the value of a colour-bearing property: not `white-space`,
// and not a mask's `black`.
const COLOUR_KEYWORD =
  /(?<![\w-])(?:background(?:-color)?|color|border(?:-[\w-]+)?|fill|stroke|outline(?:-color)?|box-shadow|text-shadow|caret-color|stop-color)\s*:[^;}]*?(?<![\w-])(?:white|black)(?![\w-])/gi;

/** Custom properties whose value carries a colour literal, in the given blocks. */
function colourTokens(defs: string[]): Set<string> {
  const out = new Set<string>();
  const literal = new RegExp(COLOUR_LITERAL.source, "i");
  for (const block of defs) {
    for (const m of block.matchAll(/(--[\w-]+)\s*:\s*([^;]+);/g)) {
      if (literal.test(m[2])) out.add(m[1]);
    }
  }
  return out;
}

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

const stylesheets = () => Object.entries(code).filter(([file]) => file.endsWith(".css"));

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

  it("gives every colour token a dark and a light value", () => {
    // A token with one value shows its dark colour in the light theme (or the
    // reverse): light text on white, or a dark box on a white page.
    const css = stylesheets().map(([, text]) => text);
    const dark = colourTokens(css.flatMap((text) => rootBlocks(text, ":root")));
    const light = colourTokens(css.flatMap((text) => rootBlocks(text, ":root.light")));
    expect(dark.size).toBeGreaterThan(30);
    expect([...dark].filter((name) => !light.has(name)), "dark only").toEqual([]);
    expect([...light].filter((name) => !dark.has(name)), "light only").toEqual([]);
  });

  it("keeps colour literals in stylesheets to the two palettes and print", () => {
    // By literal, not by luminance: a literal dark surface is as wrong in the
    // light theme as a light one was in the dark (the query builder's notices,
    // its saved-query highlight and About's version warning painted near-white
    // boxes). var() fallbacks count too: a fallback is a colour no theme
    // reaches. Print stays black on white by design.
    const hits: string[] = [];
    for (const [file, text] of stylesheets()) {
      const rest = outsidePalette(text);
      for (const m of rest.matchAll(COLOUR_LITERAL)) hits.push(`${file}: ${m[0]}`);
      for (const m of rest.matchAll(COLOUR_KEYWORD)) hits.push(`${file}: ${m[0]}`);
    }
    expect(hits).toEqual([]);
  });

  it("puts --text-on-fill on every filled control", () => {
    // --text-bright is the page's text colour, dark in the light theme, so on a
    // blue or red fill it is unreadable there; and on --accent-action (not the
    // -fill token) even white was 3.5:1 in the dark theme (the SQL editor's
    // selected completion, the query builder's Run button).
    const hits: string[] = [];
    for (const [file, text] of Object.entries(code)) {
      for (const [rule] of text.matchAll(/\{[^{}]*\}/g)) {
        const fill = /background(?:-color|Color)?\s*:\s*["']?var\((--accent-[\w-]+)\)/.exec(rule);
        const color = /(?<![\w-])color\s*:\s*["']?([^;,"'}\n]+)/.exec(rule);
        if (!fill || !color) continue;
        if (!/-fill(?:-hover)?$/.test(fill[1]) || !/var\(--text-on-fill\)/.test(color[1])) {
          hits.push(`${file}: ${rule.replace(/\s+/g, " ").slice(0, 140)}`);
        }
      }
    }
    expect(hits).toEqual([]);
    // Control: the filled controls are found.
    const filled = Object.values(code).join("\n").match(/background(?:Color)?\s*:\s*["']?var\(--accent-action-fill\)/g) ?? [];
    expect(filled.length).toBeGreaterThan(5);
  });

  it("takes colours from tokens in component code", () => {
    // A literal in a style object cannot follow the theme: #b91c1c error text
    // was dark red on the dark page. Stylesheets define the tokens; components
    // read them with var(--token).
    const hits: string[] = [];
    for (const [file, text] of Object.entries(code)) {
      if (!/\.tsx?$/.test(file) || EXPORT_PALETTE_FILE.test(file)) continue;
      for (const m of text.matchAll(COLOUR_LITERAL)) hits.push(`${file}: ${m[0]}`);
      for (const m of text.matchAll(/["'](?:white|black)["']/g)) hits.push(`${file}: ${m[0]}`);
    }
    expect(hits).toEqual([]);
  });

  it("exempts only names and files that still carry what the exemption is for", () => {
    // Controls: each allowlisted custom property is still read somewhere, the
    // exempt ERD export still carries colour literals, the exempt print blocks
    // still paint a light surface, and the palette blocks are found, so no
    // allowlist can go stale into a blanket pass.
    const all = Object.values(code).join("\n");
    for (const name of EXTERNAL) expect(all, name).toContain(`var(${name}`);
    const erdLiterals = Object.entries(code)
      .filter(([file]) => EXPORT_PALETTE_FILE.test(file))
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
    // The palette blocks are cut out, and nothing after them.
    const sample = ":root { --a: #000; } :root.light { --a: #fff; } .b { color: #123456; } .c:root { color: #654321; }";
    expect(rootBlocks(sample, ":root")).toEqual([":root { --a: #000; }"]);
    expect(rootBlocks(sample, ":root.light")).toEqual([":root.light { --a: #fff; }"]);
    expect([...outsidePalette(sample).matchAll(COLOUR_LITERAL)].map((m) => m[0])).toEqual(["#123456", "#654321"]);
    expect([...colourTokens([":root { --a: #000; --b: 1rem; --c: rgba(0,0,0,.5); --d: var(--a); }"])]).toEqual(["--a", "--c"]);
  });

  it("tells light surfaces, colour literals and colour keywords from dark ones and from prose", () => {
    // Controls for each detector, so an empty hit list is not a blind one.
    for (const light of ["#fff", "#fffbeb", "#fef2f2", "#eff6ff", "#fef3c7", "white", "rgba(255, 255, 255, 0.9)", "#ffffffcc"]) {
      expect(isLightSurface(light), light).toBe(true);
    }
    for (const dark of ["#0f172a", "var(--ui-card)", "rgba(255, 255, 255, 0.02)", "rgba(239, 68, 68, 0.12)", "transparent", "#1e293b"]) {
      expect(isLightSurface(dark), dark).toBe(false);
    }
    const literals = (s: string) => [...s.matchAll(COLOUR_LITERAL)].map((m) => m[0]);
    expect(literals(`{ color: "#b91c1c", border: "1px solid #fde68a", boxShadow: "0 0 4px rgba(0,0,0,.3)" }`)).toEqual(["#b91c1c", "#fde68a", "rgba("]);
    expect(literals(`<div>&#9881;</div> {"Customer #8"} `)).toEqual([]);
    const keywords = (css: string) => [...css.matchAll(COLOUR_KEYWORD)].length;
    expect(keywords(".a { color: white; }")).toBe(1);
    expect(keywords(".a { border: 1px solid black; }")).toBe(1);
    expect(keywords(".a { white-space: nowrap; mask-image: radial-gradient(black, transparent); }")).toBe(0);
  });

  it("scans the panes the facts are about", () => {
    // Control: the glob reaches the builder panes and every stylesheet, so an
    // empty hit list is not vacuous.
    expect(Object.keys(code)).toEqual(
      expect.arrayContaining([
        "./designer/DesignCanvas.tsx",
        "./forms/FormBuilderPane.tsx",
        "./app.css",
        "./connection/connection.css",
        "./erd/erd.css",
        "./dashboards/dashboard.css",
      ]),
    );
  });
});
