import { createContext, useCallback, useContext, useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type ReactNode, type RefObject } from 'react';
import { CheckCircle2, AlertCircle, X } from 'lucide-react';
import { cn } from '@/lib/utils';

/**
 * Minimal dependency-free toast system for transient success/error feedback
 * after mutations (create, save, delete, inline content edits). Kept small and
 * self-contained so the published editor pulls in no extra runtime dependency.
 */

export type ToastVariant = 'success' | 'error';

interface Toast {
    id: number;
    message: string;
    variant: ToastVariant;
}

interface ToastApi {
    toast: (message: string, variant?: ToastVariant) => void;
}

const ToastContext = createContext<ToastApi>({ toast: () => {} });

/**
 * How far above the window's bottom edge a notification sits, in px: clear of
 * the grid's pager. A toast at a fixed bottom-4 right-4 covered the pager's
 * buttons and its "Page 1 of 4 · 50 rows" text for its whole four seconds,
 * right after a save, when the user goes back to the grid (R2-18).
 *
 * One store per page, not a context: a host's own notices (the desktop UI's
 * shell notice, outside this editor's providers) read the same inset through
 * useToastInset, so no notification covers the pager.
 */
const TOAST_GAP_PX = 8;
const DEFAULT_TOAST_INSET_PX = 16;

const clearances = new Map<object, number>();
const clearanceListeners = new Set<() => void>();
let toastInset = DEFAULT_TOAST_INSET_PX;

function setClearance(owner: object, px: number | null): void {
    if (px === null ? !clearances.has(owner) : clearances.get(owner) === px) return;
    if (px === null) clearances.delete(owner); else clearances.set(owner, px);
    toastInset = Math.max(DEFAULT_TOAST_INSET_PX, ...clearances.values());
    clearanceListeners.forEach((listener) => listener());
}

function subscribeClearance(listener: () => void): () => void {
    clearanceListeners.add(listener);
    return () => { clearanceListeners.delete(listener); };
}

/**
 * The bottom offset, in px, for a notification fixed to the window's bottom
 * edge: 16, or just above the highest mounted grid pager. Re-renders when a
 * pager mounts, moves or goes.
 */
export function useToastInset(): number {
    return useSyncExternalStore(subscribeClearance, () => toastInset, () => DEFAULT_TOAST_INSET_PX);
}

/**
 * Keeps the toasts above `ref`'s element (the grid's pager) for as long as it
 * is mounted: they stack upward from just over its top edge, following it as
 * the window resizes or the pager wraps onto a second line.
 */
export function useToastClearance(ref: RefObject<HTMLElement | null>): void {
    useLayoutEffect(() => {
        const element = ref.current;
        if (!element) return;
        const owner = {};
        const measure = () => {
            const top = element.getBoundingClientRect().top;
            // Off screen or not laid out (display: none): nothing to clear.
            const inset = top > 0 && top < window.innerHeight ? window.innerHeight - top + TOAST_GAP_PX : null;
            setClearance(owner, inset);
        };
        measure();
        const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(measure);
        observer?.observe(element);
        observer?.observe(document.documentElement);
        window.addEventListener('resize', measure);
        return () => {
            observer?.disconnect();
            window.removeEventListener('resize', measure);
            setClearance(owner, null);
        };
    }, [ref]);
}

const AUTO_DISMISS_MS = 4000;

export function ToastProvider({ children }: { children: ReactNode }) {
    const [toasts, setToasts] = useState<Toast[]>([]);
    const nextId = useRef(0);
    const timers = useRef<Set<ReturnType<typeof setTimeout>>>(new Set());

    const dismiss = useCallback((id: number) => {
        setToasts((prev) => prev.filter((t) => t.id !== id));
    }, []);

    const toast = useCallback((message: string, variant: ToastVariant = 'success') => {
        const id = nextId.current++;
        setToasts((prev) => [...prev, { id, message, variant }]);
        const handle = setTimeout(() => {
            dismiss(id);
            timers.current.delete(handle);
        }, AUTO_DISMISS_MS);
        timers.current.add(handle);
    }, [dismiss]);

    // Clear any pending auto-dismiss timers on unmount.
    useEffect(() => {
        const pending = timers.current;
        return () => { pending.forEach(clearTimeout); };
    }, []);

    const api = useMemo(() => ({ toast }), [toast]);

    // Above the highest mounted pager.
    const bottom = useToastInset();

    return (
        <ToastContext.Provider value={api}>
            {children}
            <div
                data-print="hide"
                data-testid="toast-region"
                className="fixed right-4 z-[100] flex flex-col gap-2 max-w-sm"
                style={{ bottom }}
                role="region"
                aria-label="Notifications"
            >
                {toasts.map((t) => (
                    <div
                        key={t.id}
                        role="status"
                        className={cn(
                            'flex items-start gap-2 rounded-md border px-3 py-2 text-sm shadow-md bg-popover',
                            t.variant === 'error'
                                ? 'border-destructive/40 text-destructive'
                                : 'border-border text-foreground',
                        )}
                    >
                        {t.variant === 'error'
                            ? <AlertCircle className="size-4 shrink-0 mt-0.5" />
                            : <CheckCircle2 className="size-4 shrink-0 mt-0.5 text-green-700 dark:text-green-400" />}
                        <span className="flex-1 break-words">{t.message}</span>
                        <button
                            type="button"
                            onClick={() => dismiss(t.id)}
                            aria-label="Dismiss notification"
                            className="inline-flex size-6 shrink-0 items-center justify-center -my-1 opacity-60 hover:opacity-100"
                        >
                            <X className="size-3.5" />
                        </button>
                    </div>
                ))}
            </div>
        </ToastContext.Provider>
    );
}

export function useToast(): ToastApi {
    return useContext(ToastContext);
}
