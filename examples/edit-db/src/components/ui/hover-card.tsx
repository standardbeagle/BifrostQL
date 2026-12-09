import * as React from "react"
import { HoverCard as HoverCardPrimitive } from "radix-ui"

import { cn } from "@/lib/utils"

/**
 * The trigger a card belongs to, whether the pointer is over it now, and
 * whether it was pressed since the pointer entered it.
 */
type TriggerState = {
  element: HTMLElement | null
  pointerInside: boolean
  pressed: boolean
  dismissOnPress: boolean
  close: () => void
}
const TriggerStateContext = React.createContext<React.MutableRefObject<TriggerState> | null>(null)

/** Hovered or focused right now (`:hover` where the browser tracks it, the pointer events otherwise). */
function isEngaged({ element, pointerInside, pressed, dismissOnPress }: TriggerState): boolean {
  if (dismissOnPress && pressed) return false
  if (!element) return true
  return pointerInside || element.matches(":hover") || element.contains(document.activeElement)
}

/**
 * A card opens only if its trigger is still hovered or focused when the open
 * delay ends. Radix schedules the open on pointer enter and on focus; a click
 * on one column header's label and then straight on the next left the first
 * header's open pending, and both cards stayed up over the grid's first rows
 * after the pointer had gone.
 *
 * A press on the trigger (a click on a header's sort label, a link) closes the
 * card and keeps it shut until the pointer leaves the trigger and comes back:
 * the card's open delay ran out after the click and it popped over the rows
 * the click had just sorted (T-04). `dismissOnPress={false}` keeps a card
 * whose trigger does nothing but show it.
 */
const HoverCard = React.forwardRef<
  React.ElementRef<typeof HoverCardPrimitive.Root>,
  React.ComponentPropsWithoutRef<typeof HoverCardPrimitive.Root> & { dismissOnPress?: boolean }
>(({ open, defaultOpen, onOpenChange, dismissOnPress = true, ...props }, _ref) => {
  const trigger = React.useRef<TriggerState>({ element: null, pointerInside: false, pressed: false, dismissOnPress, close: () => {} })
  trigger.current.dismissOnPress = dismissOnPress
  const [uncontrolledOpen, setUncontrolledOpen] = React.useState(defaultOpen ?? false)
  const controlled = open !== undefined
  const handleOpenChange = React.useCallback((next: boolean) => {
    if (next && !isEngaged(trigger.current)) return
    if (!controlled) setUncontrolledOpen(next)
    onOpenChange?.(next)
  }, [controlled, onOpenChange])
  trigger.current.close = () => {
    if (!controlled) setUncontrolledOpen(false)
    onOpenChange?.(false)
  }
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
>(({ onPointerEnter, onPointerLeave, onPointerDown, ...props }, ref) => {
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
        if (trigger) {
          trigger.current.pointerInside = false
          trigger.current.pressed = false
        }
        onPointerLeave?.(event)
      }}
      onPointerDown={(event) => {
        if (trigger?.current.dismissOnPress) {
          trigger.current.pressed = true
          trigger.current.close()
        }
        onPointerDown?.(event)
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
