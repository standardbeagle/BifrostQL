import type { ApiProfile } from './types';
import { WarningIcon } from '../lib/icons';

interface ProfileDropdownProps {
  profiles: ApiProfile[];
  activeId: string;
  onSelect: (id: string) => void;
  /**
   * Set when the profile list could not be fetched and `profiles` is the raw
   * fallback. Without it a broken endpoint is indistinguishable from a
   * connection that legitimately exposes one profile.
   */
  unavailableReason?: string | null;
}

/**
 * Header profile picker. Shown only when there is a choice to make: a
 * connection with a single profile rendered a permanently disabled
 * "Profile: Database (raw)" select in the header's prime spot, a control that
 * could never be used and named nothing a user knows (R2-19). When the list
 * could not be loaded at all, it is shown and says so, instead of silently
 * presenting the fallback as the server's answer.
 */
export function ProfileDropdown({
  profiles,
  activeId,
  onSelect,
  unavailableReason,
}: ProfileDropdownProps) {
  const disabled = profiles.length <= 1;
  if (disabled && !unavailableReason) return null;
  return (
    <label
      className="bifrost-profile-picker"
      style={{
        display: 'flex',
        alignItems: 'center',
        gap: 6,
        marginRight: 12,
        fontSize: 12,
      }}
      title={
        unavailableReason
          ? undefined
          : disabled
            ? 'This connection exposes a single profile'
            : undefined
      }
    >
      <span>Profile</span>
      <select
        aria-label="Profile"
        value={activeId}
        disabled={disabled}
        onChange={(e) => onSelect(e.target.value)}
        style={{
          background: 'transparent',
          color: 'inherit',
          border: '1px solid currentColor',
          borderRadius: 4,
          padding: '2px 8px',
          font: 'inherit',
          fontSize: 12,
          cursor: disabled ? 'not-allowed' : 'pointer',
          opacity: disabled ? 0.5 : 1,
        }}
      >
        {profiles.map((p) => (
          <option key={p.id} value={p.id}>
            {p.label}
          </option>
        ))}
      </select>
      {unavailableReason && (
        <span
          data-testid="profiles-unavailable"
          role="status"
          title={unavailableReason}
          style={{ color: 'var(--status-danger-text)', fontSize: 11, whiteSpace: 'nowrap' }}
        >
          <WarningIcon size={12} style={{ verticalAlign: '-2px', marginRight: 3 }} />profiles unavailable
        </span>
      )}
    </label>
  );
}
