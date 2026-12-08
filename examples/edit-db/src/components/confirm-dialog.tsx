import { ReactNode } from 'react';
import {
    Dialog,
    DialogContent,
    DialogDescription,
    DialogFooter,
    DialogHeader,
    DialogTitle,
} from '@/components/ui/dialog';
import { Button } from '@/components/ui/button';

interface ConfirmDialogProps {
    open: boolean;
    onOpenChange: (open: boolean) => void;
    title: string;
    description: ReactNode;
    confirmLabel?: string;
    cancelLabel?: string;
    variant?: 'default' | 'destructive';
    isPending?: boolean;
    /**
     * The id of the element (inside `description`) that says why the action
     * is known to fail. While set, the confirm button stays focusable but is
     * aria-disabled, does nothing, and is described by that element: a
     * confirm never offers an action it has just predicted will be refused.
     */
    blockedReasonId?: string;
    onConfirm: () => void;
}

export function ConfirmDialog({
    open,
    onOpenChange,
    title,
    description,
    confirmLabel = 'Confirm',
    cancelLabel = 'Cancel',
    variant = 'default',
    isPending = false,
    blockedReasonId,
    onConfirm,
}: ConfirmDialogProps) {
    const blocked = blockedReasonId !== undefined;
    return (
        <Dialog open={open} onOpenChange={onOpenChange}>
            <DialogContent showCloseButton={false}>
                <DialogHeader>
                    <DialogTitle>{title}</DialogTitle>
                    <DialogDescription asChild>
                        <div>{description}</div>
                    </DialogDescription>
                </DialogHeader>
                <DialogFooter>
                    <Button
                        variant="outline"
                        onClick={() => onOpenChange(false)}
                        disabled={isPending}
                    >
                        {cancelLabel}
                    </Button>
                    <Button
                        variant={variant === 'destructive' ? 'destructive' : 'default'}
                        onClick={blocked ? undefined : onConfirm}
                        disabled={isPending}
                        aria-disabled={blocked ? true : undefined}
                        aria-describedby={blockedReasonId}
                        className={blocked ? 'opacity-50 cursor-not-allowed' : undefined}
                    >
                        {isPending ? `${confirmLabel}…` : confirmLabel}
                    </Button>
                </DialogFooter>
            </DialogContent>
        </Dialog>
    );
}
