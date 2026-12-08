/**
 * Puts text on the clipboard. Call it inside the click or key handler, even
 * when the text is still being fetched: pass the promise. WebKit (the Linux
 * and macOS desktop webviews) allows a clipboard write only during the user's
 * gesture, so a write issued after an `await` is refused; a `ClipboardItem`
 * built from the promise is accepted, and filled when the text arrives.
 *
 * Where the async Clipboard API is missing or refused, the older copy command
 * on a hidden textarea is tried, after which focus returns where it was.
 * Rejects when nothing works, so the caller can say the copy failed.
 */
export async function copyText(text: string | Promise<string>): Promise<void> {
    const clipboard = typeof navigator !== 'undefined' ? navigator.clipboard : undefined;
    if (typeof text !== 'string' && clipboard?.write && typeof ClipboardItem !== 'undefined') {
        try {
            const blob = text.then((t) => new Blob([t], { type: 'text/plain' }));
            await clipboard.write([new ClipboardItem({ 'text/plain': blob })]);
            return;
        } catch {
            // Fall through: write the text once it is here.
        }
    }
    const value = await text;
    try {
        if (clipboard?.writeText) {
            await clipboard.writeText(value);
            return;
        }
    } catch {
        // Fall through to the copy command.
    }
    const previous = document.activeElement as HTMLElement | null;
    const area = document.createElement('textarea');
    area.value = value;
    area.setAttribute('readonly', '');
    area.setAttribute('aria-hidden', 'true');
    area.style.position = 'fixed';
    area.style.opacity = '0';
    document.body.appendChild(area);
    try {
        area.select();
        if (!document.execCommand('copy')) throw new Error('the clipboard is not available.');
    } finally {
        area.remove();
        previous?.focus({ preventScroll: true });
    }
}
