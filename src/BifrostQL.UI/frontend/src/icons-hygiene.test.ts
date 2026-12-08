import { describe, expect, it } from "vitest";

// R2-19: the welcome Connect card's icon was ⚙ (&#9881;), drawn by Windows
// WebView2 as a colour emoji beside the drawn play icon; ⚠ marked three
// warnings the same way. Icons come from lib/icons.tsx (inline SVG in the
// grid's icon style). This scans the shell's own markup for a character, or an
// HTML entity, in the ranges a browser may give emoji presentation.
const raw = import.meta.glob(["./**/*.tsx", "!./**/*.test.tsx", "!./**/*.stories.tsx"], {
  query: "?raw",
  import: "default",
  eager: true,
}) as Record<string, string>;

// Comments may name the glyphs they replaced; code is what renders.
const stripComments = (text: string) => text.replace(/\/\*[\s\S]*?\*\//g, "").replace(/^\s*\/\/.*$/gm, "");

const EMOJI_RANGES: Array<[number, number]> = [
  [0x2300, 0x23ff], // misc technical (⌚ ⏰ ⏳)
  [0x2600, 0x27bf], // misc symbols and dingbats (⚙ ⚠ ✅ ❌)
  [0x2b00, 0x2bff], // arrows and stars (⭐ ⬆)
  [0x1f000, 0x1faff], // pictographs and emoji proper
];
const inEmojiRange = (cp: number) => EMOJI_RANGES.some(([lo, hi]) => cp >= lo && cp <= hi);

export function emojiGlyphs(text: string): string[] {
  const hits: string[] = [];
  for (const ch of stripComments(text)) {
    if (inEmojiRange(ch.codePointAt(0)!)) hits.push(ch);
  }
  for (const m of stripComments(text).matchAll(/&#(x[0-9a-f]+|\d+);/gi)) {
    const cp = m[1][0].toLowerCase() === "x" ? parseInt(m[1].slice(1), 16) : Number(m[1]);
    if (inEmojiRange(cp)) hits.push(m[0]);
  }
  return hits;
}

describe("shell icons are drawn, never emoji-capable symbols", () => {
  it("finds no emoji-range glyph in any component's markup", () => {
    const offenders = Object.entries(raw).flatMap(([file, text]) => emojiGlyphs(text).map((glyph) => `${file}: ${glyph}`));
    expect(offenders).toEqual([]);
  });

  it("detects the glyphs and entities it is about, and ignores comments", () => {
    // Controls, so an empty hit list is not a blind one.
    expect(emojiGlyphs(`<div>&#9881;</div>`)).toEqual(["&#9881;"]);
    expect(emojiGlyphs(`{'⚠'} warning`)).toEqual(["⚠"]);
    expect(emojiGlyphs(`<span>🚀</span>`)).toEqual(["🚀"]);
    expect(emojiGlyphs(`/* was ⚙ */ <b>&#8212;</b> {"Customer #8"}`)).toEqual([]);
    // The glob reaches the welcome screen and the icon set.
    expect(Object.keys(raw)).toEqual(expect.arrayContaining(["./connection/WelcomePanel.tsx", "./lib/icons.tsx"]));
  });
});
