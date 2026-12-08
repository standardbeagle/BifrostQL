/** Page sizes a URL may restore when the table configures no `pageSizeOptions`. */
export const DEFAULT_PAGE_SIZE_OPTIONS: readonly number[] = [10, 25, 50, 100];

/**
 * The page sizes a table accepts from outside its own code (the URL, browser
 * history): the configured `pageSizeOptions`, or the defaults, plus the
 * table's initial page size so its own default always round-trips.
 */
export function resolveAllowedPageSizes(
  pageSizeOptions: readonly number[] | undefined,
  initialPageSize: number,
): readonly number[] {
  const options = pageSizeOptions ?? DEFAULT_PAGE_SIZE_OPTIONS;
  return options.includes(initialPageSize)
    ? options
    : [...options, initialPageSize];
}

/**
 * `requested` when it is an allowed page size, otherwise `fallback`. A page
 * size read from a URL is user input: `?table_size=1000000` must not turn
 * into a million-row request.
 */
export function clampPageSize(
  requested: number | undefined,
  allowed: readonly number[],
  fallback: number,
): number {
  return requested !== undefined && allowed.includes(requested)
    ? requested
    : fallback;
}

/**
 * The page sizes to offer under the server's row ceiling (`_maxQueryRows`,
 * its `max-query-rows`). The server returns at most that many rows whatever
 * limit is asked for, so a larger size would show fewer rows than it says
 * and throw the page count off. Sizes above the ceiling are left out and the
 * ceiling itself is offered in their place; `capped` says it happened, so the
 * pager can name the limit. An unknown ceiling keeps every option.
 */
export function pageSizesUnderCeiling(
  options: readonly number[],
  ceiling: number | undefined,
): { sizes: number[]; capped: boolean } {
  if (ceiling === undefined || !Number.isInteger(ceiling) || ceiling < 1) {
    return { sizes: [...options], capped: false };
  }
  const sizes = options.filter((n) => n <= ceiling);
  const capped = sizes.length < options.length;
  if (capped && !sizes.includes(ceiling)) sizes.push(ceiling);
  return { sizes, capped };
}
