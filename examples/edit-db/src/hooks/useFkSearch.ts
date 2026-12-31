import { useEffect, useState } from 'react';

/**
 * Debounced search state shared by the FK dropdowns (edit form and column
 * filter). The option-list fetch is deferred until the dropdown opens
 * (fetch-on-open) so a form with many FK fields doesn't fire a query per field
 * on dialog mount; the debounce keeps each keystroke from firing a query.
 * Closing the dropdown resets the search so the next open starts clean.
 */
export function useFkSearch() {
    const [search, setSearch] = useState('');
    const [debounced, setDebounced] = useState('');
    const [open, setOpen] = useState(false);

    useEffect(() => {
        const t = setTimeout(() => setDebounced(search), 300);
        return () => clearTimeout(t);
    }, [search]);

    const onOpenChange = (isOpen: boolean) => {
        setOpen(isOpen);
        if (!isOpen) { setSearch(''); setDebounced(''); }
    };

    return { search, setSearch, debounced, open, onOpenChange };
}
