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
    last = null;
    const target = [...doc.querySelectorAll<HTMLElement>('[data-dialog-focus-fallback]')]
      .find((el) => !el.closest('[hidden],[inert],[aria-hidden="true"]'));
    target?.focus({ preventScroll: true });
  });
  doc.addEventListener('focusin', onFocusIn);
  observer.observe(doc.body, { childList: true, subtree: true });
  return () => {
    doc.removeEventListener('focusin', onFocusIn);
    observer.disconnect();
  };
}
