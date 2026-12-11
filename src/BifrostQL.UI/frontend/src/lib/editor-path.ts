/**
 * The editor route the window was opened on: the address bar's path and query.
 *
 * At the root a query is not the editor's: edit-db has no root route that
 * reads one, and its router splits `/?x=1` into two segments that its `/`
 * route does not match, so the Data pane drew nothing at all, not even its
 * "Select a Table" start page, until a table was picked (H-35). A window
 * opened on a link or through a proxy that adds a query got that blank pane.
 * A table route keeps its query: that is the grid's filter and sort state.
 */
export function editorPathFrom(pathname: string, search: string): string {
  const path = pathname || "/";
  return path === "/" ? "/" : `${path}${search}`;
}
