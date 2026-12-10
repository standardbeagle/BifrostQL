import { useCallback, useRef, useEffect, useState } from 'react';
import { createPortal } from 'react-dom';
import { Copy, Pencil, Trash2 } from 'lucide-react';
import { Button } from '@/components/ui/button';
import {
    DropdownMenu,
    DropdownMenuContent,
    DropdownMenuItem,
    DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';
import { ROW_COPY_LABELS, type RowCopyFormat } from '@/lib/grid-copy';

/**
 * The grid's trailing column that holds a hovered row's actions. Its cells are
 * empty until a row is hovered or focused; the toolbar then renders INSIDE
 * that row's cell, never over another cell.
 */
export const ROW_ACTIONS_COLUMN_ID = '_actions';

/**
 * The actions column's width in px for `count` buttons: each button is 1.5rem
 * with a 0.125rem gap, the toolbar has 0.25rem of padding a side and a 1px
 * border, and the cell keeps 4px either side of it. Measured from the root
 * font size, so a larger default text size widens the column with the buttons.
 */
export function rowActionsColumnWidth(count: number, rootFontPx = rootFontSize()): number {
    if (count <= 0) return 0;
    const rem = 1.5 * count + 0.125 * (count - 1) + 0.5;
    return Math.ceil(rem * rootFontPx) + 2 + 8;
}

function rootFontSize(): number {
    if (typeof window === 'undefined') return 16;
    const px = parseFloat(window.getComputedStyle(document.documentElement).fontSize);
    return Number.isFinite(px) && px > 0 ? px : 16;
}

interface RowActionsProps {
    /** The hovered row; the toolbar renders into its actions cell. */
    anchorEl: HTMLElement;
    onEdit?: () => void;
    onDelete?: () => void;
    /** Copy the row as TSV, JSON or an SQL INSERT (G-10). */
    onCopy?: (format: RowCopyFormat) => void;
    onMouseEnter: () => void;
    onDismiss: () => void;
}

/**
 * The hovered row's action toolbar (Copy, Edit, Delete), rendered into the
 * row's own cell in the trailing actions column ({@link ROW_ACTIONS_COLUMN_ID}).
 *
 * It used to float over the row's right edge, on top of the last data cell:
 * that cell's own controls ("Open in side column" on a child-count or FK
 * cell) sat under the toolbar's Delete button, so a click aimed at them
 * opened the delete confirm instead (T-01). The column is sticky to the
 * grid's right edge, so a horizontally scrolled grid keeps it in view, and
 * the toolbar covers nothing but its own cell at any width or zoom.
 *
 * Render it inside the table's React tree, so the grid's keyboard handlers
 * see keys from its buttons, and outside the memoized row, so only the
 * hovered row's cell changes.
 *
 * Keyboard: the grid stays one Tab stop (UI-053). The actions cell is the
 * row's last cell, so End on a focused row reaches it (focusing it shows the
 * toolbar) and Enter moves into its buttons, as in any cell with controls
 * (useGridKeyboard); Escape comes back out.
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
    const slot = anchorEl.querySelector<HTMLElement>(`td[data-col-id="${ROW_ACTIONS_COLUMN_ID}"]`);

    // The row it belongs to left the page (a filter or navigation re-rendered
    // the grid), or has no actions cell: dismiss rather than keep a toolbar
    // for a row that is gone (UI-014). Runs after every render of the grid.
    useEffect(() => {
        if (anchorEl.isConnected && slot) return;
        onDismiss();
    });

    // Dismiss on a tap/click outside the toolbar — the touch equivalent of
    // mouse-leave, since a held-open toolbar has no pointer to leave.
    useEffect(() => {
        const onDocPointerDown = (e: PointerEvent) => {
            const el = ref.current;
            if (!el || el.contains(e.target as Node)) return;
            // A mouse click in the hovered row (a cell, a double-click to edit)
            // keeps the pointer on the row: its toolbar stays. It was dismissed,
            // and no pointer enter came to bring it back until the pointer
            // left the row.
            if (e.pointerType === 'mouse' && anchorEl.contains(e.target as Node)) return;
            onDismiss();
        };
        document.addEventListener('pointerdown', onDocPointerDown);
        return () => document.removeEventListener('pointerdown', onDocPointerDown);
    }, [onDismiss, anchorEl]);

    if (!slot) return null;
    return createPortal(
        <div
            ref={setToolbar}
            data-print="hide"
            data-row-actions=""
            className="absolute inset-y-0 right-1 my-auto flex h-fit items-center gap-0.5 rounded-md border border-border bg-popover px-1 py-0.5 shadow-md"
            onClick={(e) => e.stopPropagation()}
            onPointerEnter={onMouseEnter}
            // Mouse only, like the row: a finger lifting off a button also
            // "leaves", and would dismiss the copy menu it just opened.
            onPointerLeave={(e) => { if (e.pointerType === 'mouse') onDismiss(); }}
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
        </div>,
        slot,
    );
}
