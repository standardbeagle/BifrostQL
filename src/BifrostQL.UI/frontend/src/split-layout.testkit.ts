/**
 * Test support for the narrow-window split rule in app.css (.bifrost-split,
 * A-04/A-05). jsdom has no layout and does not apply app.css, so a pane test
 * checks the two things the rule depends on: the classes are on the row and its
 * columns, and no inline style sets what the narrow media query changes (an
 * inline value outranks the stylesheet, so an inline width kept the column
 * side by side at 375 px).
 */
// What the narrow rule sets on a side or the main column. flex-direction is the
// row's alone: a column may lay out its own content in a column.
const OVERRIDDEN = ["width", "flex", "flex-basis", "flex-shrink", "flex-grow", "border-right", "max-height"];

export function splitProblems(row: HTMLElement, side: HTMLElement, main: HTMLElement): string[] {
  const problems: string[] = [];
  if (!row.classList.contains("bifrost-split")) problems.push("row lacks .bifrost-split");
  if (side.parentElement !== row) problems.push("side is not a child of the row");
  if (main.parentElement !== row) problems.push("main is not a child of the row");
  if (!side.classList.contains("bifrost-split__side")) problems.push("side lacks .bifrost-split__side");
  if (!main.classList.contains("bifrost-split__main")) problems.push("main lacks .bifrost-split__main");
  if (row.style.flexDirection !== "") problems.push("row sets flex-direction inline");
  for (const [name, el] of [["row", row], ["side", side], ["main", main]] as const) {
    for (const property of OVERRIDDEN) {
      if (el.style.getPropertyValue(property) !== "") problems.push(`${name} sets ${property} inline`);
    }
  }
  return problems;
}
