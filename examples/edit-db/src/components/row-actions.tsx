import { useCallback, useRef, useEffect, useState } from 'react';
import { Copy, Pencil, Trash2 } from 'lucide-react';
import { Button } from '@/components/ui/button';
import {
    DropdownMenu,
    DropdownMenuContent,
    DropdownMenuItem,
    DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';
import { ROW_COPY_LABELS, type RowCopyFormat } from '@/lib/grid-copy';

interface RowActionsProps {
    anchorEl: HTMLElement;
    onEdit?: () => void;
    onDelete?: () => void;
    /** Copy the row as TSV, JSON or an SQL INSERT (G-10). */
    onCopy?: (format: RowCopyFormat) => void;
    onMouseEnter: () => void;
    onDismiss: () => void;
}

/**
 * Floating row action toolbar using the Popover API.
 * Overlays the row it's anchored to — pinned to the row's right edge and
 * vertically centered — so the buttons sit ON the row and are easy to reach,
 * rather than floating below it.
 */
export function RowActions({ anchorEl, onEdit, onDelete, onCopy, onMouseEnter, onDismiss }: RowActionsProps) {
    const ref = useRef<HTMLDivElement | null>(null);
    // The copy menu renders INSIDE the toolbar: portalled to <body>, a click on
    // it was a click outside the toolbar, which dismissed the toolbar (and the
    // menu with it) before the item ran.
    const [menuHost, setMenuHost] = useState<HTMLDivElement | null>(null);
    // Stable, so the menu host is set once, not cleared and set on every render.
    const setToolbar = useCallback((el: HTMLDivElement | null) => {
        ref.current = el;
        setMenuHost(el);
    }, []);

    useEffect(() => {
        const el = ref.current;
        if (!el) return;
        const update = () => {
            const rowRect = anchorEl.getBoundingClientRect();
            const popH = el.offsetHeight;
            const popW = el.offsetWidth;
            // Center vertically within the row; pin to the right edge, clamped to
            // the viewport so a horizontally-scrolled row keeps the toolbar visible.
            el.style.top = `${rowRect.top + (rowRect.height - popH) / 2}px`;
            const left = Math.min(rowRect.right - popW - 8, window.innerWidth - popW - 8);
            el.style.left = `${Math.max(8, left)}px`;
        };
        update();
        el.showPopover();
        // Follow the row when the grid scrolls or the window resizes.
        window.addEventListener('scroll', update, true);
        window.addEventListener('resize', update);
        return () => {
            window.removeEventListener('scroll', update, true);
            window.removeEventListener('resize', update);
            try { el.hidePopover(); } catch { /* already hidden */ }
        };
    }, [anchorEl]);

    // The row it belongs to left the page (a filter or navigation re-rendered the
    // grid): a detached row measures 0,0, and the toolbar sat over the logo at
    // the top-left of the page (UI-014). Runs after every render of the grid.
    useEffect(() => {
        if (anchorEl.isConnected) return;
        try { ref.current?.hidePopover(); } catch { /* already hidden */ }
        onDismiss();
    });

    // Dismiss on a tap/click outside the toolbar — the touch equivalent of
    // mouse-leave, since a held-open overlay has no pointer to leave.
    useEffect(() => {
        const onDocPointerDown = (e: PointerEvent) => {
            const el = ref.current;
            if (el && !el.contains(e.target as Node)) onDismiss();
        };
        document.addEventListener('pointerdown', onDocPointerDown);
        return () => document.removeEventListener('pointerdown', onDocPointerDown);
    }, [onDismiss]);

    return (
        <div
            ref={setToolbar}
            // @ts-expect-error popover attribute not yet in React types
            popover="manual"
            data-print="hide"
            className="flex items-center gap-0.5 rounded-md border border-border bg-popover px-1 py-0.5 shadow-md m-0"
            style={{ position: 'fixed' }}
            onClick={(e) => e.stopPropagation()}
            onMouseEnter={onMouseEnter}
            onMouseLeave={onDismiss}
            onFocusCapture={onMouseEnter}
            onBlur={(e) => { if (!e.currentTarget.contains(e.relatedTarget as Node | null)) onDismiss(); }}
        >
            {onCopy && (
                <DropdownMenu modal={false}>
                    <DropdownMenuTrigger asChild>
                        <Button
                            variant="ghost"
                            size="icon-sm"
                            aria-label="Copy row"
                            title="Copy row as TSV, JSON or SQL INSERT"
                            className="size-6"
                        >
                            <Copy className="size-3.5" />
                        </Button>
                    </DropdownMenuTrigger>
                    <DropdownMenuContent align="end" container={menuHost}>
                        {(Object.keys(ROW_COPY_LABELS) as RowCopyFormat[]).map((format) => (
                            <DropdownMenuItem key={format} onSelect={() => onCopy(format)}>
                                Copy as {ROW_COPY_LABELS[format]}
                            </DropdownMenuItem>
                        ))}
                    </DropdownMenuContent>
                </DropdownMenu>
            )}
            {onEdit && (
                <Button
                    variant="ghost"
                    size="icon-sm"
                    onClick={onEdit}
                    aria-label="Edit row"
                    title="Edit"
                    className="size-6"
                >
                    <Pencil className="size-3.5" />
                </Button>
            )}
            {onDelete && (
                <Button
                    variant="ghost"
                    size="icon-sm"
                    onClick={onDelete}
                    aria-label="Delete row"
                    title="Delete"
                    className="size-6 text-destructive hover:text-destructive"
                >
                    <Trash2 className="size-3.5" />
                </Button>
            )}
        </div>
    );
}
