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
