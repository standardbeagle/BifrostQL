import * as React from "react"
import { Slot } from "@radix-ui/react-slot"
import { cva, type VariantProps } from "class-variance-authority"

import { cn } from "@/lib/utils"

/**
 * How a filled button (primary, destructive, the form runner's Save) looks
 * when it does nothing: `disabled`, or `aria-disabled` (kept focusable so its
 * reason is read). Dimming alone left the fill: a disabled Add stayed a blue
 * button with a faded label, and read as enabled. It takes the muted surface
 * and text instead, and its hover keeps that look. A disabled control is
 * exempt from the contrast minimum (WCAG 1.4.3); this reads as off in both
 * themes. Every variant also dims ({@link DISABLED_DIM}).
 */
export const DISABLED_FILL =
  "disabled:bg-muted disabled:text-muted-foreground disabled:border-muted aria-disabled:bg-muted aria-disabled:text-muted-foreground aria-disabled:border-muted aria-disabled:hover:bg-muted"

/** Every button, filled or not, dims when it does nothing; an aria-disabled one also shows the not-allowed cursor. */
export const DISABLED_DIM =
  "disabled:pointer-events-none disabled:opacity-50 aria-disabled:cursor-not-allowed aria-disabled:opacity-50"

const buttonVariants = cva(
  `inline-flex items-center justify-center gap-2 whitespace-nowrap rounded-md text-sm font-medium ring-offset-background transition-colors focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 ${DISABLED_DIM} [&_svg]:pointer-events-none [&_svg]:size-4 [&_svg]:shrink-0`,
  {
    variants: {
      variant: {
        default: `bg-primary-fill text-primary-foreground hover:bg-primary-fill/90 ${DISABLED_FILL}`,
        destructive:
          `bg-destructive-fill text-destructive-foreground hover:bg-destructive-fill/90 ${DISABLED_FILL}`,
        outline:
          "border border-input bg-background text-foreground hover:bg-accent hover:text-accent-foreground",
        secondary:
          "bg-secondary text-secondary-foreground hover:bg-secondary/80",
        ghost: "text-foreground hover:bg-accent hover:text-accent-foreground",
        link: "text-primary underline-offset-4 hover:underline",
      },
      size: {
        default: "h-10 px-4 py-2",
        sm: "h-9 rounded-md px-3",
        lg: "h-11 rounded-md px-8",
        icon: "h-10 w-10",
        "icon-sm": "h-8 w-8 rounded-md",
      },
    },
    defaultVariants: {
      variant: "default",
      size: "default",
    },
  }
)

export interface ButtonProps
  extends React.ButtonHTMLAttributes<HTMLButtonElement>,
    VariantProps<typeof buttonVariants> {
  asChild?: boolean
}

const Button = React.forwardRef<HTMLButtonElement, ButtonProps>(
  ({ className, variant, size, asChild = false, ...props }, ref) => {
    const Comp = asChild ? Slot : "button"
    return (
      <Comp
        className={cn(buttonVariants({ variant, size, className }))}
        ref={ref}
        {...props}
      />
    )
  }
)
Button.displayName = "Button"

export { Button, buttonVariants }
