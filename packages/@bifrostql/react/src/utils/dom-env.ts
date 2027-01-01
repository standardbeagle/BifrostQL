/**
 * Whether a browser `window` is available: false during SSR, and false under
 * React Native, whose `window` global is an alias of the JS global with no
 * `addEventListener`, `location`, `history` or `innerWidth`.
 */
export function canAccessWindow(): boolean {
  return (
    typeof window !== 'undefined' &&
    typeof window.addEventListener === 'function'
  );
}

/**
 * Whether the page's address can be read and replaced: false during SSR and
 * under React Native.
 */
export function canAccessUrl(): boolean {
  return (
    typeof window !== 'undefined' &&
    typeof window.location?.href === 'string' &&
    typeof window.history?.replaceState === 'function'
  );
}
