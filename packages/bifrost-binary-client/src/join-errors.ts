/** One message out of a server's errors: a space after a sentence, "; " after anything else. */
export const joinErrors = (errors: readonly string[]): string =>
  errors.reduce((text, error) =>
    text ? text + (/[.!?]$/.test(text) ? " " : "; ") + error : error,
  "");
