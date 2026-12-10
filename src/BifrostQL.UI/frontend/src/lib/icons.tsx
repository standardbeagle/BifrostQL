/**
 * The shell's few line icons, drawn as inline SVG in the edit-db editor's icon
 * style (lucide's 24-unit grid, 2px round strokes in currentColor) so the
 * welcome screen, the header and the panes match the grid's toolbar icons.
 *
 * Never a symbol character instead: Windows WebView2 gives ⚙ (U+2699) and ⚠
 * (U+26A0) colour-emoji presentation, so the welcome Connect card showed an
 * emoji gear beside the drawn play icon (R2-19). icons-hygiene.test.ts fails
 * on an emoji-range character in shell markup.
 */
import type { SVGProps } from 'react';

type IconProps = Omit<SVGProps<SVGSVGElement>, 'children'> & { size?: number };

function Icon({ size = 16, children, ...rest }: IconProps & { children: React.ReactNode }) {
  return (
    <svg
      viewBox="0 0 24 24"
      width={size}
      height={size}
      fill="none"
      stroke="currentColor"
      strokeWidth={2}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
      {...rest}
    >
      {children}
    </svg>
  );
}

/** A database cylinder (lucide `database`). */
export function DatabaseIcon(props: IconProps) {
  return (
    <Icon {...props}>
      <ellipse cx="12" cy="5" rx="9" ry="3" />
      <path d="M3 5v14a9 3 0 0 0 18 0V5" />
      <path d="M3 12a9 3 0 0 0 18 0" />
    </Icon>
  );
}

/** A warning triangle (lucide `triangle-alert`). */
export function WarningIcon(props: IconProps) {
  return (
    <Icon {...props}>
      <path d="m21.73 18-8-14a2 2 0 0 0-3.48 0l-8 14A2 2 0 0 0 4 21h16a2 2 0 0 0 1.73-3" />
      <path d="M12 9v4" />
      <path d="M12 17h.01" />
    </Icon>
  );
}

/** A pushpin (lucide `pin`): the Assistant's pin proposal. */
export function PinIcon(props: IconProps) {
  return (
    <Icon {...props}>
      <path d="M12 17v5" />
      <path d="M9 10.76a2 2 0 0 1-1.11 1.79l-1.78.9A2 2 0 0 0 5 15.24V16a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-.76a2 2 0 0 0-1.11-1.79l-1.78-.9A2 2 0 0 1 15 10.76V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H8a2 2 0 0 0 0 4 1 1 0 0 1 1 1z" />
    </Icon>
  );
}

/** Sparkles (lucide `sparkles`): the Assistant. */
export function SparklesIcon(props: IconProps) {
  return (
    <Icon {...props}>
      <path d="M9.94 15.5A2 2 0 0 0 8.5 14.06l-6.13-1.58a.5.5 0 0 1 0-.96L8.5 9.94A2 2 0 0 0 9.94 8.5l1.58-6.13a.5.5 0 0 1 .96 0L14.06 8.5A2 2 0 0 0 15.5 9.94l6.13 1.58a.5.5 0 0 1 0 .96L15.5 14.06a2 2 0 0 0-1.44 1.44l-1.58 6.13a.5.5 0 0 1-.96 0z" />
      <path d="M20 3v4" />
      <path d="M22 5h-4" />
    </Icon>
  );
}

/** A paper plane (lucide `send-horizontal`): send a message. */
export function SendIcon(props: IconProps) {
  return (
    <Icon {...props}>
      <path d="M3.71 3.56a.5.5 0 0 0-.65.65L5.9 11.3a2 2 0 0 1 0 1.4l-2.84 7.09a.5.5 0 0 0 .65.65l18-8a.5.5 0 0 0 0-.92z" />
      <path d="M6 12h16" />
    </Icon>
  );
}

/** A check mark (lucide `check`): a finished step. */
export function CheckIcon(props: IconProps) {
  return (
    <Icon {...props}>
      <path d="M20 6 9 17l-5-5" />
    </Icon>
  );
}

/** A key (lucide `key-round`): a missing API key. */
export function KeyIcon(props: IconProps) {
  return (
    <Icon {...props}>
      <path d="M2.59 18.41A2 2 0 0 0 2 19.83V21a1 1 0 0 0 1 1h3a1 1 0 0 0 1-1v-1a1 1 0 0 1 1-1h1a1 1 0 0 0 1-1v-1a1 1 0 0 1 1-1h.17a2 2 0 0 0 1.42-.59l.81-.81a6.5 6.5 0 1 0-4-4z" />
      <circle cx="16.5" cy="7.5" r=".5" fill="currentColor" />
    </Icon>
  );
}

/** A table grid (lucide `table`): tables the assistant needs. */
export function TableIcon(props: IconProps) {
  return (
    <Icon {...props}>
      <path d="M12 3v18" />
      <rect width="18" height="18" x="3" y="3" rx="2" />
      <path d="M3 9h18" />
      <path d="M3 15h18" />
    </Icon>
  );
}

/** A filled square (lucide `square`): stop a running answer. */
export function StopIcon(props: IconProps) {
  return (
    <Icon {...props}>
      <rect width="14" height="14" x="5" y="5" rx="2" fill="currentColor" />
    </Icon>
  );
}
