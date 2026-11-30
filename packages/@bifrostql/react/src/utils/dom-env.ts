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
