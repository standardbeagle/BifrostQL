/**
 * When the focused element leaves the page (a deleted report's Delete button,
 * a saved query's Rename button after the query is removed), the browser drops
 * focus to <body> and the next Tab starts from the top of the window (WCAG
 * 2.4.3). This puts focus on the visible pane's fallback region instead: the
 * element marked `data-dialog-focus-fallback` (each pane's <main>, edit-db's
 * grid region) that is not inside a hidden pane. UI-055.
 *
 * A dialog's own focus return runs too: if it lands focus first, this does
 * nothing; if this lands first, the dialog's return moves focus on from here.
 * The fallback may not be on the page yet when focus is lost: a profile switch
 * or transport toggle remounts the editor, whose region returns only once the
 * schema has loaded. The lost focus stays pending until a fallback mounts, or
 * until the user clicks or focuses something themselves. (Not a key press: the
 * Delete key that removes the focused row is one.)
 *
 * Returns the uninstall function.
 */
export function installFocusRescue(doc: Document = document): () => void {
  let last: Element | null = null;
  const onFocusIn = (event: FocusEvent) => {
    last = event.target instanceof Element ? event.target : null;
  };
  const observer = new MutationObserver(() => {
    if (!last || last.isConnected) return;
    const active = doc.activeElement;
    if (active && active !== doc.body) return;
    const target = [...doc.querySelectorAll<HTMLElement>('[data-dialog-focus-fallback]')]
      .find((el) => !el.closest('[hidden],[inert],[aria-hidden="true"]'));
    // No region yet: keep the loss pending, the next mutation may mount one.
    if (!target) return;
    last = null;
    target.focus({ preventScroll: true });
  });
  // The user chose where focus goes (a click on blank space leaves it on <body>).
  const onUserInput = () => { last = null; };
  doc.addEventListener('focusin', onFocusIn);
  doc.addEventListener('pointerdown', onUserInput, true);
  observer.observe(doc.body, { childList: true, subtree: true });
  return () => {
    doc.removeEventListener('focusin', onFocusIn);
    doc.removeEventListener('pointerdown', onUserInput, true);
    observer.disconnect();
  };
}
