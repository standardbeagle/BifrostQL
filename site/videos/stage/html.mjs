// The one HTML escape for the stage pages built in Node (schema-page.mjs,
// console-page.mjs). It escapes quotes as well as & < >, because the pages put
// values inside attributes (data-table="...", src="...") as well as text; the
// per-page copies escaped only & < >, so a name holding `"` ended the attribute.
export const escapeHtml = (s) =>
  String(s ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
