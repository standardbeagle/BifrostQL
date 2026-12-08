/**
 * Makes everything outside `keep` inert, the way a modal popup's background
 * behaves, and returns the function that undoes it.
 *
 * Radix Select is always modal: while its list is open it sets aria-hidden on
 * every sibling of the list's portal (the app root included) and traps focus in
 * the list. aria-hidden alone leaves the page's buttons and inputs focusable
 * inside a hidden region, which is what axe reports as aria-hidden-focus
 * (serious) with the grid's Group by open. `inert` matches what the user can
 * actually do (nothing outside the list until it closes): it removes the
 * background from both the accessibility tree and the focus order.
 *
 * It walks the same elements Radix hides (the siblings of each ancestor up to
 * <body>) and touches only those that were not inert already, so undoing it
 * never releases an element something else made inert.
 */
export function inertOthers(keep: Element): () => void {
    const changed: HTMLElement[] = [];
    for (let node: Element | null = keep; node && node !== document.body && node.parentElement; node = node.parentElement) {
        for (const sibling of node.parentElement.children) {
            if (sibling === node || !(sibling instanceof HTMLElement)) continue;
            if (sibling.inert || sibling.hasAttribute('inert') || sibling.tagName === 'SCRIPT' || sibling.tagName === 'STYLE') continue;
            sibling.inert = true;
            // jsdom and older engines have no `inert` property: the attribute is
            // what assistive tech, axe and the tests read.
            sibling.setAttribute('inert', '');
            changed.push(sibling);
        }
    }
    return () => {
        for (const el of changed) {
            el.inert = false;
            el.removeAttribute('inert');
        }
    };
}
