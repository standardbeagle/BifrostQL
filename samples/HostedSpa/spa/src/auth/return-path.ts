/**
 * The page a signed-out visitor asked for, so the sign-in can lead there. Read
 * from the address, which `HashPathProvider` keeps in step with the screen.
 */
let asked = '/';
let signedOut = false;

/** Called as a gate closes: the visitor asked for the page of this gate. */
export function rememberReturnPath(): void {
  const path = window.location.hash.slice(1);
  asked = !signedOut && path && path !== '/login' ? path : '/';
  signedOut = false;
}

/**
 * Called at a sign-out. The gate that closes next closes because of it, so the
 * page behind it was not asked for and the next sign-in starts at `/`.
 */
export function forgetReturnPath(): void {
  signedOut = true;
}

export function returnPath(): string {
  return asked;
}
