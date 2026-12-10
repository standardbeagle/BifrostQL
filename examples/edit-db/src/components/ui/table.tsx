import * as React from "react"

import { cn } from "@/lib/utils"

/**
 * Table dimension constants — single source of truth for row sizing.
 * These drive both the CSS (via inline style) and the fit-to-container calculation.
 * Change these to adjust data density across the entire app.
 */
export const TABLE_ROW_HEIGHT = 40;
export const TABLE_HEADER_HEIGHT = 32;

/**
 * The least a grid's scrolling body is given: its header and three rows (the
 * header renders at row height). The grid's toolbar, chips and pager come on
 * top, however far they wrap, and the region holding the grid scrolls when
 * there is not room for every grid it holds. A nested detail level used to be
 * sized as a whole box (11rem), so at 150% zoom, where the toolbar wraps, its
 * rows got about 20px between toolbar and pager; and the main grid above a
 * fixed-height detail panel was squeezed to one row, or none.
 */
export const GRID_BODY_MIN_ROWS = 3;
export const GRID_BODY_MIN_HEIGHT = (GRID_BODY_MIN_ROWS + 1) * TABLE_ROW_HEIGHT;

/**
 * `containerStyle` styles the box that scrolls the table sideways, e.g. a
 * `scrollPaddingRight` so a cell scrolled into view (focus, scrollIntoView)
 * stops short of a column pinned to the right edge rather than under it.
 */
function Table({ className, containerStyle, ...props }: React.ComponentProps<"table"> & { containerStyle?: React.CSSProperties }) {
  return (
    <div
      data-slot="table-container"
      className="relative w-full h-full overflow-x-auto"
      style={containerStyle}
    >
      <table
        data-slot="table"
        className={cn("min-w-full caption-bottom text-sm border-separate border-spacing-0", className)}
        {...props}
      />
    </div>
  )
}

function TableHeader({ className, ...props }: React.ComponentProps<"thead">) {
  return (
    <thead
      data-slot="table-header"
      className={cn("[&_tr]:border-b", className)}
      {...props}
    />
  )
}

// forwardRef: the data grid measures its body to window long pages (useRowWindow).
const TableBody = React.forwardRef<HTMLTableSectionElement, React.ComponentProps<"tbody">>(function TableBody({ className, ...props }, ref) {
  return (
    <tbody
      ref={ref}
      data-slot="table-body"
      className={cn("[&_tr:last-child]:border-0 [&_tr:nth-child(even)]:bg-muted/25", className)}
      {...props}
    />
  )
})

function TableFooter({ className, ...props }: React.ComponentProps<"tfoot">) {
  return (
    <tfoot
      data-slot="table-footer"
      className={cn(
        "border-t bg-muted/50 font-medium [&>tr]:last:border-b-0",
        className
      )}
      {...props}
    />
  )
}

// forwardRef: React 18 drops a ref passed to a function component, and the
// data grid refocuses its row after an inline edit (data-table.tsx).
const TableRow = React.forwardRef<HTMLTableRowElement, React.ComponentProps<"tr">>(function TableRow({ className, style, ...props }, ref) {
  return (
    <tr
      ref={ref}
      data-slot="table-row"
      className={cn(
        "border-b transition-colors hover:bg-muted/50 data-[state=selected]:bg-muted",
        className
      )}
      style={{ height: TABLE_ROW_HEIGHT, ...style }}
      {...props}
    />
  )
})

function TableHead({ className, style, ...props }: React.ComponentProps<"th">) {
  return (
    <th
      data-slot="table-head"
      className={cn(
        "focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary px-2 text-left align-middle font-medium whitespace-nowrap overflow-hidden text-ellipsis text-muted-foreground text-xs border-r border-border last:border-r-0 [&:has([role=checkbox])]:pr-0 [&>[role=checkbox]]:translate-y-[2px]",
        className
      )}
      style={{ height: TABLE_HEADER_HEIGHT, ...style }}
      {...props}
    />
  )
}

function TableCell({ className, ...props }: React.ComponentProps<"td">) {
  return (
    <td
      data-slot="table-cell"
      className={cn(
        "focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary px-2 py-1 align-middle whitespace-nowrap text-[13px] overflow-hidden text-ellipsis border-r border-border last:border-r-0 [&:has([role=checkbox])]:pr-0 [&>[role=checkbox]]:translate-y-[2px]",
        className
      )}
      {...props}
    />
  )
}

function TableCaption({
  className,
  ...props
}: React.ComponentProps<"caption">) {
  return (
    <caption
      data-slot="table-caption"
      className={cn("mt-4 text-sm text-muted-foreground", className)}
      {...props}
    />
  )
}

/**
 * The height of the rows a windowed table body leaves out (`useRowWindow`), in
 * a body of its own so the data rows' zebra stripes (nth-child) are not
 * shifted, and hidden from assistive technology: aria-rowcount/aria-rowindex
 * say where the rendered rows sit. Keyboards skip it (`data-grid-spacer`).
 * `rowHeight` is the table's row height (the data grid's by default).
 */
const TableWindowSpacer = React.forwardRef<HTMLTableSectionElement, { rows: number; colSpan: number; rowHeight?: number }>(
  function TableWindowSpacer({ rows, colSpan, rowHeight = TABLE_ROW_HEIGHT }, ref) {
    return (
      <tbody ref={ref} aria-hidden="true" data-grid-spacer="">
        <tr data-grid-spacer="" style={{ height: rows * rowHeight }}>
          <td colSpan={colSpan} style={{ padding: 0, border: 0 }} />
        </tr>
      </tbody>
    )
  }
)

export {
  Table,
  TableHeader,
  TableBody,
  TableFooter,
  TableHead,
  TableRow,
  TableCell,
  TableCaption,
  TableWindowSpacer,
}
