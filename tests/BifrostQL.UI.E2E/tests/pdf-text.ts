import { inflateSync } from 'zlib';

/**
 * Just enough of a PDF reader to assert on what Chromium's `page.pdf()` prints:
 * the page count and each page's text. It reads the Skia/PDF output Chromium
 * writes (classic objects, FlateDecode streams, fonts with a ToUnicode CMap)
 * and nothing more, so a print test can check page-box content such as
 * "Page 2 of 5", which exists only on paper, never in the DOM.
 */
export interface PdfText {
  /**
   * One entry per page, in page order: the glyphs shown, one line per text
   * object. Skia positions words rather than printing space glyphs, so assert
   * on {@link compact} text ("Page1of3"), not on spacing.
   */
  pages: string[];
}

/** Text with all whitespace removed, for spacing-independent assertions. */
export const compact = (text: string): string => text.replace(/\s+/g, '');

interface PdfObject { dict: string; stream?: Buffer }

function readObjects(pdf: Buffer): Map<number, PdfObject> {
  const objects = new Map<number, PdfObject>();
  const text = pdf.toString('latin1');
  const header = /(\d+) 0 obj\b/g;
  let match: RegExpExecArray | null;
  while ((match = header.exec(text))) {
    const start = match.index + match[0].length;
    const end = text.indexOf('endobj', start);
    if (end < 0) break;
    const body = text.slice(start, end);
    const streamAt = body.search(/\bstream\r?\n/);
    if (streamAt < 0) {
      objects.set(Number(match[1]), { dict: body });
    } else {
      const dict = body.slice(0, streamAt);
      const dataStart = start + streamAt + body.slice(streamAt).match(/^stream\r?\n/)![0].length;
      const length = Number(/\/Length (\d+)/.exec(dict)?.[1]);
      const raw = pdf.subarray(dataStart, dataStart + length);
      let stream: Buffer = raw;
      if (/\/FlateDecode/.test(dict)) {
        try { stream = inflateSync(raw); } catch { stream = raw; }
      }
      objects.set(Number(match[1]), { dict, stream });
    }
    header.lastIndex = end;
  }
  return objects;
}

interface CMap { bytes: number; map: Map<number, string> }

function hexToUtf16(hex: string): string {
  let out = '';
  for (let i = 0; i + 4 <= hex.length; i += 4) out += String.fromCharCode(parseInt(hex.slice(i, i + 4), 16));
  return out;
}

function parseCMap(source: string): CMap {
  const range = /begincodespacerange\s*<([0-9A-Fa-f]+)>/.exec(source);
  const bytes = range ? range[1].length / 2 : 2;
  const map = new Map<number, string>();
  for (const block of source.matchAll(/beginbfchar([\s\S]*?)endbfchar/g)) {
    for (const pair of block[1].matchAll(/<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>/g)) map.set(parseInt(pair[1], 16), hexToUtf16(pair[2]));
  }
  for (const block of source.matchAll(/beginbfrange([\s\S]*?)endbfrange/g)) {
    for (const entry of block[1].matchAll(/<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>\s*(<[0-9A-Fa-f]+>|\[[^\]]*\])/g)) {
      const lo = parseInt(entry[1], 16);
      const hi = parseInt(entry[2], 16);
      if (entry[3].startsWith('[')) {
        const items = [...entry[3].matchAll(/<([0-9A-Fa-f]+)>/g)].map((m) => hexToUtf16(m[1]));
        items.forEach((item, i) => map.set(lo + i, item));
      } else {
        const base = entry[3].slice(1, -1);
        const first = parseInt(base, 16);
        for (let code = lo; code <= hi; code++) map.set(code, hexToUtf16((first + code - lo).toString(16).padStart(base.length, '0')));
      }
    }
  }
  return { bytes, map };
}

function decodeShown(token: string, cmap: CMap | undefined): string {
  let codes: number[] = [];
  if (token.startsWith('<')) {
    const hex = token.slice(1, -1).replace(/\s+/g, '');
    const width = (cmap?.bytes ?? 2) * 2;
    for (let i = 0; i + width <= hex.length; i += width) codes.push(parseInt(hex.slice(i, i + width), 16));
  } else {
    const body = token.slice(1, -1).replace(/\\([nrtbf()\\]|[0-7]{1,3})/g, (_, esc: string) =>
      /^[0-7]/.test(esc) ? String.fromCharCode(parseInt(esc, 8)) : ({ n: '\n', r: '\r', t: '\t', b: '\b', f: '\f' } as Record<string, string>)[esc] ?? esc);
    codes = [...body].map((ch) => ch.charCodeAt(0));
  }
  return codes.map((code) => cmap?.map.get(code) ?? (cmap ? '' : String.fromCharCode(code))).join('');
}

function refsOf(dict: string, key: string): number[] {
  const value = new RegExp(`/${key}\\s*(\\[[^\\]]*\\]|\\d+ 0 R)`).exec(dict)?.[1] ?? '';
  return [...value.matchAll(/(\d+) 0 R/g)].map((m) => Number(m[1]));
}

/** The page count and the text of each page of a Chromium-printed PDF. */
export function readPdfText(pdf: Buffer): PdfText {
  const objects = readObjects(pdf);
  const cmaps = new Map<number, CMap>();
  const fontCMap = (fontRef: number): CMap | undefined => {
    const font = objects.get(fontRef);
    const toUnicode = font && refsOf(font.dict, 'ToUnicode')[0];
    if (!toUnicode) return undefined;
    if (!cmaps.has(toUnicode)) cmaps.set(toUnicode, parseCMap(objects.get(toUnicode)?.stream?.toString('latin1') ?? ''));
    return cmaps.get(toUnicode);
  };
  // Page order: walk the page tree from the catalog's /Pages.
  const catalog = [...objects.values()].find((o) => /\/Type\s*\/Catalog/.test(o.dict));
  const order: number[] = [];
  const walk = (ref: number) => {
    const node = objects.get(ref);
    if (!node) return;
    if (/\/Type\s*\/Pages\b/.test(node.dict)) refsOf(node.dict, 'Kids').forEach(walk);
    else if (/\/Type\s*\/Page\b/.test(node.dict)) order.push(ref);
  };
  if (catalog) refsOf(catalog.dict, 'Pages').forEach(walk);
  const pages = order.map((ref) => {
    const page = objects.get(ref)!;
    let resources = page.dict;
    const resourceRef = /\/Resources\s*(\d+) 0 R/.exec(page.dict)?.[1];
    if (resourceRef) resources = objects.get(Number(resourceRef))?.dict ?? '';
    const fonts = new Map<string, number>();
    let fontBlock = /\/Font\s*<<([\s\S]*?)>>/.exec(resources)?.[1];
    const fontDictRef = /\/Font\s*(\d+) 0 R/.exec(resources)?.[1];
    if (!fontBlock && fontDictRef) fontBlock = objects.get(Number(fontDictRef))?.dict;
    for (const f of (fontBlock ?? '').matchAll(/\/([^\s/<>]+)\s*(\d+) 0 R/g)) fonts.set(f[1], Number(f[2]));
    let out = '';
    for (const content of refsOf(page.dict, 'Contents')) {
      const ops = objects.get(content)?.stream?.toString('latin1') ?? '';
      let cmap: CMap | undefined;
      // Text-show operands (hex or literal strings, alone or in TJ arrays), font
      // selections, and text-object/line ends, in content order.
      const token = /\/([^\s/<>[\]()]+)\s+[\d.]+\s+Tf|<[0-9A-Fa-f\s]*>|\((?:\\.|[^\\)])*\)|\bET\b|\bT\*|\bTd\b|\bTD\b|\]\s*TJ|\bTj\b/g;
      let t: RegExpExecArray | null;
      while ((t = token.exec(ops))) {
        if (t[1] !== undefined) { const fontRef = fonts.get(t[1]); cmap = fontRef !== undefined ? fontCMap(fontRef) : undefined; }
        else if (t[0].startsWith('<') || t[0].startsWith('(')) out += decodeShown(t[0], cmap);
        else if (t[0] === 'ET') out += '\n';
      }
    }
    return out;
  });
  return { pages };
}
