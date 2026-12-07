import { useId, useState } from 'react';
import {
    Dialog,
    DialogContent,
    DialogDescription,
    DialogFooter,
    DialogHeader,
    DialogTitle,
} from '@/components/ui/dialog';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';

interface PromptDialogProps {
    open: boolean;
    onOpenChange: (open: boolean) => void;
    title: string;
    /** The text field's visible label. */
    label: string;
    description?: string;
    /** The text the field starts with each time the dialog opens. */
    initialValue?: string;
    confirmLabel?: string;
    cancelLabel?: string;
    /** Called with the trimmed text; never called with an empty string. */
    onSubmit: (value: string) => void;
}

/**
 * An in-app text prompt (a name for a save, a rename), in place of the
 * browser's window.prompt: that one is unstyled, blocks the page, and cannot
 * be themed, labelled or tested.
 */
export function PromptDialog({
    open,
    onOpenChange,
    title,
    label,
    description,
    initialValue = '',
    confirmLabel = 'OK',
    cancelLabel = 'Cancel',
    onSubmit,
}: PromptDialogProps) {
    const [value, setValue] = useState(initialValue);
    const inputId = useId();
    // Each opening starts from initialValue. Adjusted during render (React's
    // "storing information from previous renders"), not in an effect, so the
    // first open frame already shows it.
    const [openedWith, setOpenedWith] = useState<string | null>(open ? initialValue : null);
    const openKey = open ? initialValue : null;
    if (openKey !== openedWith) {
        setOpenedWith(openKey);
        if (openKey !== null) setValue(openKey);
    }
    const trimmed = value.trim();
    return (
        <Dialog open={open} onOpenChange={onOpenChange}>
            <DialogContent showCloseButton={false}>
                <form
                    onSubmit={(e) => {
                        e.preventDefault();
                        if (trimmed) onSubmit(trimmed);
                    }}
                    className="grid gap-4"
                >
                    <DialogHeader>
                        <DialogTitle>{title}</DialogTitle>
                        <DialogDescription className={description ? undefined : 'sr-only'}>
                            {description ?? label}
                        </DialogDescription>
                    </DialogHeader>
                    <div className="grid gap-2">
                        <label htmlFor={inputId} className="text-sm font-medium">{label}</label>
                        <Input id={inputId} value={value} autoFocus onChange={(e) => setValue(e.target.value)} />
                    </div>
                    <DialogFooter>
                        <Button type="button" variant="outline" onClick={() => onOpenChange(false)}>
                            {cancelLabel}
                        </Button>
                        <Button type="submit" disabled={!trimmed}>
                            {confirmLabel}
                        </Button>
                    </DialogFooter>
                </form>
            </DialogContent>
        </Dialog>
    );
}
