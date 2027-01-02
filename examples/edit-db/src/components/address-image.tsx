import { useState } from 'react';
import { Image as ImageIcon } from 'lucide-react';
import { imageFileName, imageHost } from '../lib/image-address';

/**
 * A picture loaded from an address stored in the database. Render it only after
 * the reader asked to see it: the address can name any server. That server is
 * not told which page asked.
 */
export function AddressImage({ address }: { address: string }) {
    const [failedAddress, setFailedAddress] = useState<string | null>(null);
    if (failedAddress === address) {
        return (
            <p role="status" className="text-sm text-muted-foreground">
                The picture could not be loaded from this address.
            </p>
        );
    }
    return (
        <img
            key={address}
            src={address}
            alt={imageFileName(address)}
            referrerPolicy="no-referrer"
            className="max-h-[60vh] max-w-full rounded-md border border-border object-contain"
            onError={() => setFailedAddress(address)}
        />
    );
}

/** A grid cell that holds a picture's address: its file name, and a button that opens the picture. */
export function ImageAddressCell({ address, onOpen }: { address: string; onOpen: () => void }) {
    const name = imageFileName(address);
    return (
        <button
            type="button"
            title={address}
            aria-label={`Show picture ${name} from ${imageHost(address)}`}
            // The grid row selects on click; opening a picture is not selecting.
            onClick={(e) => { e.stopPropagation(); onOpen(); }}
            className="inline-flex max-w-full items-center gap-1.5 text-left text-primary hover:underline"
        >
            <ImageIcon className="size-3.5 shrink-0" aria-hidden="true" />
            <span className="truncate">{name}</span>
        </button>
    );
}
