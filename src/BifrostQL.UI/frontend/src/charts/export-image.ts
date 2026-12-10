/**
 * A chart, or a whole dashboard, as a PNG, with no raster library (spec D9).
 *
 * The element is drawn onto a canvas in document order: each box's
 * background and border, each SVG (serialized with every `var(--token)`
 * resolved to the colour it computes to, because custom properties do not
 * survive serialization: an exported chart would otherwise draw black), and
 * each run of text outside an SVG at the place the browser laid it out
 * (a recharts legend, a KPI card, a table tile). Controls (buttons, inputs,
 * selects) and anything marked `data-export="skip"` are left out.
 */

const VAR = /var\(\s*(--[\w-]+)\s*(?:,\s*([^()]*(?:\([^()]*\)[^()]*)*))?\)/g;

/** `value` with every var(--x[, fallback]) replaced by what `lookup` says --x is. */
export function resolveVars(value: string, lookup: (name: string) => string): string {
  let out = value;
  // Nested var() fallbacks resolve from the inside out.
  for (let pass = 0; pass < 5 && out.includes("var("); pass++) {
    out = out.replace(VAR, (_, name: string, fallback?: string) => lookup(name).trim() || (fallback ?? "").trim() || "currentColor");
  }
  return out;
}

/** A custom property's value as the element sees it (inherited), else as the document root defines it. */
export function tokenLookup(element: Element): (name: string) => string {
  const own = typeof getComputedStyle === "function" ? getComputedStyle(element) : null;
  const root = typeof getComputedStyle === "function" ? getComputedStyle(document.documentElement) : null;
  return (name) => own?.getPropertyValue(name).trim() || root?.getPropertyValue(name).trim() || document.documentElement.style.getPropertyValue(name).trim();
}

const PAINT = ["fill", "stroke", "stop-color", "color", "opacity", "fill-opacity", "stroke-opacity", "stroke-width", "stroke-dasharray", "font-family", "font-size", "font-weight", "text-anchor", "dominant-baseline", "visibility", "display"] as const;

/**
 * A standalone SVG document of `svg`: every attribute and inline style has
 * its var() references resolved, and each element carries the paint and font
 * the page computed for it, so the file draws the same outside the page.
 */
export function serializeSvg(svg: SVGSVGElement): string {
  const clone = svg.cloneNode(true) as SVGSVGElement;
  const originals = [svg, ...Array.from(svg.querySelectorAll("*"))];
  const copies = [clone, ...Array.from(clone.querySelectorAll("*"))];
  originals.forEach((original, index) => {
    const copy = copies[index];
    const lookup = tokenLookup(original);
    for (const attribute of Array.from(copy.attributes)) {
      if (attribute.value.includes("var(")) copy.setAttribute(attribute.name, resolveVars(attribute.value, lookup));
    }
    const computed = typeof getComputedStyle === "function" ? getComputedStyle(original) : null;
    if (computed) {
      for (const property of PAINT) {
        const value = computed.getPropertyValue(property);
        if (value && !value.includes("var(")) (copy as SVGElement).style.setProperty(property, value);
      }
    }
    const style = copy.getAttribute("style");
    if (style?.includes("var(")) copy.setAttribute("style", resolveVars(style, lookup));
  });
  const box = svg.getBoundingClientRect();
  if (!clone.getAttribute("width") && box.width) clone.setAttribute("width", String(box.width));
  if (!clone.getAttribute("height") && box.height) clone.setAttribute("height", String(box.height));
  clone.setAttribute("xmlns", "http://www.w3.org/2000/svg");
  clone.setAttribute("xmlns:xlink", "http://www.w3.org/1999/xlink");
  return new XMLSerializer().serializeToString(clone);
}

const SKIP = "button, input, select, textarea, [data-export='skip']";
const transparent = (colour: string) => !colour || colour === "transparent" || /rgba\([^)]*,\s*0\)$/.test(colour);

/** The first opaque background up the tree: what the exported image is painted on. */
function backgroundOf(element: Element): string {
  for (let node: Element | null = element; node; node = node.parentElement) {
    const colour = getComputedStyle(node).backgroundColor;
    if (!transparent(colour)) return colour;
  }
  // Nothing opaque above it: the page's own surface token, so the theme still holds.
  return getComputedStyle(document.documentElement).getPropertyValue("--void").trim() || "Canvas";
}

function loadSvg(markup: string): Promise<HTMLImageElement> {
  return new Promise((resolve, reject) => {
    const image = new Image();
    image.onload = () => resolve(image);
    image.onerror = () => reject(new Error("The chart could not be drawn as an image."));
    image.src = `data:image/svg+xml;charset=utf-8,${encodeURIComponent(markup)}`;
  });
}

type Step = { kind: "box"; rect: DOMRect; background: string; border: string; borderWidth: number } | { kind: "svg"; rect: DOMRect; markup: string } | { kind: "text"; rects: DOMRect[]; text: string; font: string; color: string };

/** What to draw, in document order, with each piece's place on the page. */
function plan(root: Element): Step[] {
  const steps: Step[] = [];
  const visit = (element: Element) => {
    if (element !== root && element.matches(SKIP)) return;
    const style = getComputedStyle(element);
    if (style.display === "none" || style.visibility === "hidden") return;
    if (element instanceof SVGSVGElement) { steps.push({ kind: "svg", rect: element.getBoundingClientRect(), markup: serializeSvg(element) }); return; }
    const borderWidth = parseFloat(style.borderTopWidth) || 0;
    if (element !== root && (!transparent(style.backgroundColor) || (borderWidth > 0 && style.borderTopStyle !== "none"))) {
      steps.push({ kind: "box", rect: element.getBoundingClientRect(), background: style.backgroundColor, border: style.borderTopColor, borderWidth });
    }
    for (const child of Array.from(element.childNodes)) {
      if (child.nodeType === Node.TEXT_NODE) {
        const text = child.textContent?.replace(/\s+/g, " ").trim();
        if (!text) continue;
        const range = document.createRange();
        range.selectNodeContents(child);
        steps.push({ kind: "text", rects: Array.from(range.getClientRects()), text, font: `${style.fontWeight} ${style.fontSize} ${style.fontFamily}`, color: style.color });
      } else if (child instanceof Element) visit(child);
    }
  };
  visit(root);
  return steps;
}

/**
 * `root` drawn onto a canvas at `scale` (2 for a crisp image at the film's
 * zoom), as a PNG blob. Text that wrapped onto several lines is drawn on the
 * first line's box, word by word across the lines.
 */
export async function renderElementPng(root: Element, scale = 2): Promise<Blob> {
  const frame = root.getBoundingClientRect();
  const canvas = document.createElement("canvas");
  canvas.width = Math.max(1, Math.ceil(frame.width * scale));
  canvas.height = Math.max(1, Math.ceil(frame.height * scale));
  const context = canvas.getContext("2d");
  if (!context) throw new Error("This browser cannot draw an image.");
  context.scale(scale, scale);
  context.fillStyle = backgroundOf(root);
  context.fillRect(0, 0, frame.width, frame.height);
  const steps = plan(root);
  const images = await Promise.all(steps.map((step) => step.kind === "svg" ? loadSvg(step.markup) : Promise.resolve(null)));
  steps.forEach((step, index) => {
    if (step.kind === "box") {
      const x = step.rect.left - frame.left, y = step.rect.top - frame.top;
      if (!transparent(step.background)) { context.fillStyle = step.background; context.fillRect(x, y, step.rect.width, step.rect.height); }
      if (step.borderWidth > 0 && !transparent(step.border)) { context.strokeStyle = step.border; context.lineWidth = step.borderWidth; context.strokeRect(x + step.borderWidth / 2, y + step.borderWidth / 2, step.rect.width - step.borderWidth, step.rect.height - step.borderWidth); }
    } else if (step.kind === "svg") {
      const image = images[index];
      if (image && step.rect.width > 0 && step.rect.height > 0) context.drawImage(image, step.rect.left - frame.left, step.rect.top - frame.top, step.rect.width, step.rect.height);
    } else {
      context.font = step.font;
      context.fillStyle = step.color;
      context.textBaseline = "top";
      const words = step.text.split(" ");
      let word = 0;
      for (const rect of step.rects) {
        let line = "";
        while (word < words.length && context.measureText(line ? `${line} ${words[word]}` : words[word]).width <= rect.width + 1) line = line ? `${line} ${words[word++]}` : words[word++];
        if (!line && word < words.length) line = words[word++];
        context.fillText(line, rect.left - frame.left, rect.top - frame.top + Math.max(0, (rect.height - parseFloat(step.font.split(" ")[1])) / 2));
      }
    }
  });
  return new Promise((resolve, reject) => canvas.toBlob((blob) => blob ? resolve(blob) : reject(new Error("The image could not be encoded.")), "image/png"));
}
