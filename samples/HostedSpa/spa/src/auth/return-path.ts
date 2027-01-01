/**
 * The page a signed-out visitor asked for, so the sign-in can lead there. Read
 * from the address, which `HashPathProvider` keeps in step with the screen.
 */
let asked = '/';

export function rememberReturnPath(): void {
  const path = window.location.hash.slice(1);
  asked = path && path !== '/login' ? path : '/';
}

export function forgetReturnPath(): void {
  asked = '/';
}

export function returnPath(): string {
  return asked;
}
