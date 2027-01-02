import { resolveDisplayFormat } from './format-value';
import type { Column } from '../types/schema';

const IMAGE_PATH = /\.(?:avif|bmp|gif|ico|jpe?g|png|svg|webp)$/i;

/**
 * The address of the picture a cell points at, or null when the cell shows as
 * ordinary text. Only a column with `display-format: image` holds picture
 * addresses, and only an absolute http(s) address whose path ends in an image
 * extension is one: WordPress keeps page addresses (`/?p=12`) in the same column
 * as its media files. The address is data from the database, so nothing may load
 * it until the reader opens the cell.
 */
export function imageAddressOf(value: unknown, column: Column): string | null {
    if (typeof value !== 'string' || resolveDisplayFormat(column) !== 'image') return null;
    let url: URL;
    try {
        url = new URL(value.trim());
    } catch {
        return null;
    }
    if (url.protocol !== 'http:' && url.protocol !== 'https:') return null;
    return IMAGE_PATH.test(url.pathname) ? url.href : null;
}

/** The file name an image address ends in, decoded for reading. */
export function imageFileName(address: string): string {
    const last = new URL(address).pathname.split('/').pop() ?? '';
    try {
        return decodeURIComponent(last);
    } catch {
        return last;
    }
}

/** The server an image address loads from, with its port when it names one. */
export function imageHost(address: string): string {
    return new URL(address).host;
}
