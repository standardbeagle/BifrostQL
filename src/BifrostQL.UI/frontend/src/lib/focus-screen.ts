/**
 * Move focus to a new screen's main region when the screen changes and focus
 * was left on nothing (WCAG 2.4.3). Connecting swaps the connection form for
 * the editor, so the focused Connect button unmounts and focus fell to <body>:
 * the next Tab started from the top of the page. UI-055.
 *
 * The editor mounts its main a few frames later (lazy schema), so this retries
 * for up to `frames` animation frames. Returns a cancel function.
 */
export function focusScreen(doc: Document = document, frames = 60): () => void {
  let handle = 0;
  let left = frames;
  const attempt = () => {
    const active = doc.activeElement;
    // The user (or the screen itself) already put focus somewhere: leave it.
    if (active && active !== doc.body) return;
    const target = doc.querySelector<HTMLElement>('#edit-db-main') ?? doc.querySelector<HTMLElement>('main');
    if (target) {
      if (!target.hasAttribute('tabindex')) target.setAttribute('tabindex', '-1');
      target.focus({ preventScroll: true });
      return;
    }
    if (--left > 0) handle = requestAnimationFrame(attempt);
  };
  handle = requestAnimationFrame(attempt);
  return () => cancelAnimationFrame(handle);
}
