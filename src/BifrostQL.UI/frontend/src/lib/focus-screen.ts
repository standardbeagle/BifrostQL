/**
 * Move focus to a new screen's main region when the screen changes and focus
 * was left on nothing (WCAG 2.4.3). Connecting swaps the connection form for
 * the editor, so the focused Connect button unmounts and focus fell to <body>:
 * the next Tab started from the top of the page. UI-055.
 *
 * The editor mounts its main only once the schema has loaded, which takes as
 * long as the server does: seconds on a cold start. So this does not give up
 * after a number of frames (it used to stop after 60, about a second, and a
 * slow schema left focus on <body>). It watches the page until a main region
 * is there to take focus, and again if the main it focused is replaced (the
 * "Reconnecting…" main gives way to the editor's). It stops when the user
 * moves focus or clicks (their choice wins), after `timeoutMs`,
 * or when the returned cancel function is called.
 */
export function focusScreen(doc: Document = document, timeoutMs = 60_000): () => void {
  const view = doc.defaultView ?? window;
  let focused: HTMLElement | null = null;
  let done = false;

  const attempt = () => {
    if (done) return;
    const active = doc.activeElement;
    // Focus is somewhere: leave it. A main we focused that has since left the
    // page drops focus to <body>, so the next attempt finds the new one.
    if (active && active !== doc.body) return;
    const target = doc.querySelector<HTMLElement>('#edit-db-main') ?? doc.querySelector<HTMLElement>('main');
    if (!target) return;
    if (!target.hasAttribute('tabindex')) target.setAttribute('tabindex', '-1');
    focused = target;
    target.focus({ preventScroll: true });
  };

  const observer = new view.MutationObserver(attempt);
  const onFocusIn = (event: FocusEvent) => {
    // The user (or the screen itself) put focus somewhere else.
    if (event.target !== focused) stop();
  };
  const stop = () => {
    if (done) return;
    done = true;
    observer.disconnect();
    view.cancelAnimationFrame(frame);
    view.clearTimeout(deadline);
    doc.removeEventListener('focusin', onFocusIn, true);
    doc.removeEventListener('pointerdown', stop, true);
  };

  observer.observe(doc.body, { childList: true, subtree: true });
  doc.addEventListener('focusin', onFocusIn, true);
  doc.addEventListener('pointerdown', stop, true);
  const deadline = view.setTimeout(stop, timeoutMs);
  // The new screen has committed by the next frame.
  const frame = view.requestAnimationFrame(attempt);
  return stop;
}
