import * as React from "react"
import { HoverCard as HoverCardPrimitive } from "radix-ui"

import { cn } from "@/lib/utils"

/** The trigger a card belongs to, and whether the pointer is over it now. */
type TriggerState = { element: HTMLElement | null; pointerInside: boolean }
const TriggerStateContext = React.createContext<React.MutableRefObject<TriggerState> | null>(null)

/** Hovered or focused right now (`:hover` where the browser tracks it, the pointer events otherwise). */
function isEngaged({ element, pointerInside }: TriggerState): boolean {
  if (!element) return true
  return pointerInside || element.matches(":hover") || element.contains(document.activeElement)
}

/**
 * A card opens only if its trigger is still hovered or focused when the open
 * delay ends. Radix schedules the open on pointer enter and on focus; a click
 * on one column header's label and then straight on the next left the first
 * header's open pending, and both cards stayed up over the grid's first rows
 * after the pointer had gone.
 */
const HoverCard = React.forwardRef<
  React.ElementRef<typeof HoverCardPrimitive.Root>,
  React.ComponentPropsWithoutRef<typeof HoverCardPrimitive.Root>
>(({ open, defaultOpen, onOpenChange, ...props }, _ref) => {
  const trigger = React.useRef<TriggerState>({ element: null, pointerInside: false })
  const [uncontrolledOpen, setUncontrolledOpen] = React.useState(defaultOpen ?? false)
  const controlled = open !== undefined
  const handleOpenChange = React.useCallback((next: boolean) => {
    if (next && !isEngaged(trigger.current)) return
    if (!controlled) setUncontrolledOpen(next)
    onOpenChange?.(next)
  }, [controlled, onOpenChange])
  return (
    <TriggerStateContext.Provider value={trigger}>
      <HoverCardPrimitive.Root
        data-slot="hover-card"
        open={controlled ? open : uncontrolledOpen}
        onOpenChange={handleOpenChange}
        {...props}
      />
    </TriggerStateContext.Provider>
  )
})
HoverCard.displayName = "HoverCard"

const HoverCardTrigger = React.forwardRef<
  React.ElementRef<typeof HoverCardPrimitive.Trigger>,
  React.ComponentPropsWithoutRef<typeof HoverCardPrimitive.Trigger>
>(({ onPointerEnter, onPointerLeave, ...props }, ref) => {
  const trigger = React.useContext(TriggerStateContext)
  const setRef = React.useCallback((node: HTMLAnchorElement | null) => {
    if (trigger) trigger.current.element = node
    if (typeof ref === "function") ref(node)
    else if (ref) ref.current = node
  }, [trigger, ref])
  return (
    <HoverCardPrimitive.Trigger
      data-slot="hover-card-trigger"
      ref={setRef}
      onPointerEnter={(event) => {
        if (trigger) trigger.current.pointerInside = true
        onPointerEnter?.(event)
      }}
      onPointerLeave={(event) => {
        if (trigger) trigger.current.pointerInside = false
        onPointerLeave?.(event)
      }}
      {...props}
    />
  )
})
HoverCardTrigger.displayName = "HoverCardTrigger"

const HoverCardContent = React.forwardRef<
  React.ElementRef<typeof HoverCardPrimitive.Content>,
  React.ComponentPropsWithoutRef<typeof HoverCardPrimitive.Content>
>(({ className, align = "center", sideOffset = 4, ...props }, ref) => {
  return (
    <HoverCardPrimitive.Portal>
      <HoverCardPrimitive.Content
        ref={ref}
        data-slot="hover-card-content"
        align={align}
        sideOffset={sideOffset}
        className={cn(
          "z-50 w-64 rounded-md border bg-popover p-4 text-popover-foreground shadow-md outline-none data-[state=closed]:animate-out data-[state=closed]:fade-out-0 data-[state=closed]:zoom-out-95 data-[state=open]:animate-in data-[state=open]:fade-in-0 data-[state=open]:zoom-in-95 data-[side=bottom]:slide-in-from-top-2 data-[side=left]:slide-in-from-right-2 data-[side=right]:slide-in-from-left-2 data-[side=top]:slide-in-from-bottom-2",
          className
        )}
        {...props}
      />
    </HoverCardPrimitive.Portal>
  )
})
HoverCardContent.displayName = "HoverCardContent"

export { HoverCard, HoverCardTrigger, HoverCardContent }
