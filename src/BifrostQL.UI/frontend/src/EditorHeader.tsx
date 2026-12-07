import { ProfileDropdown } from './profiles/ProfileDropdown';
import type { ApiProfile } from './profiles/types';
import type { ConnectionInfo } from './connection';
import type { TransportMode } from './lib/transport';

export type EditorPane = 'graphql' | 'sql' | 'builder' | 'forms' | 'reports' | 'erd' | 'charts' | 'pivot' | 'dashboards';

interface EditorHeaderProps {
  connectionInfo: ConnectionInfo | null;
  apiProfiles: ApiProfile[];
  /** Reason the profile list is the raw fallback, or null when it is the server's answer. */
  profilesUnavailable?: string | null;
  activeProfileId: string;
  onSelectProfile: (id: string) => void;
  transportMode: TransportMode;
  transportConnected: boolean;
  onToggleTransport: () => void;
  sqlBridgeAvailable: boolean;
  editorPane: EditorPane;
  onSelectPane: (pane: EditorPane) => void;
  onShowAbout: () => void;
  onDisconnect: () => void;
}

/**
 * The editor view's top bar: brand, active connection name, API-profile picker,
 * GraphQL transport toggle (HTTP/JSON vs binary WebSocket, with a live
 * connection badge), the optional editor-pane switch (desktop-only), and the
 * About/Disconnect actions.
 */
export function EditorHeader({
  connectionInfo,
  apiProfiles,
  profilesUnavailable,
  activeProfileId,
  onSelectProfile,
  transportMode,
  transportConnected,
  onToggleTransport,
  sqlBridgeAvailable,
  editorPane,
  onSelectPane,
  onShowAbout,
  onDisconnect,
}: EditorHeaderProps) {
  const transportState = transportMode === 'http' ? 'http' : transportConnected ? 'connected' : 'disconnected';
  // Two rows by design: identity and session actions on top, the pane switch
  // below. One row held nine pane buttons beside them, so at 1440px it wrapped
  // wherever it overflowed and left Disconnect alone under the logo.
  return (
    <div className="bifrost-header">
      <div className="bifrost-header__bar">
        <div className="bifrost-header__brand">
          <div className="bifrost-header__logo">B</div>
          <h1>BifrostQL</h1>
        </div>
        {connectionInfo && <>
          <div className="bifrost-header__separator" />
          <span className="bifrost-database-info">{connectionInfo.name}</span>
        </>}
        <div className="bifrost-header__spacer" />
        <ProfileDropdown
          profiles={apiProfiles}
          activeId={activeProfileId}
          onSelect={onSelectProfile}
          unavailableReason={profilesUnavailable}
        />
        <div className="bifrost-transport-toggle" role="group" aria-label="GraphQL transport">
          <span
            className="bifrost-transport-toggle__dot"
            role="img"
            data-state={transportState}
            aria-label={
              transportState === 'http'
                ? 'HTTP transport'
                : transportState === 'connected'
                  ? 'Binary transport connected'
                  : 'Binary transport disconnected'
            }
            title={
              transportState === 'http'
                ? 'Editor queries route over the HTTP/JSON transport'
                : transportState === 'connected'
                  ? 'Editor queries route over the binary WebSocket transport (connected)'
                  : 'Binary WebSocket transport disconnected; reconnecting'
            }
          />
          <button
            type="button"
            className="bifrost-header__toggle"
            onClick={onToggleTransport}
            aria-pressed={transportMode === 'binary'}
            title="Route editor queries over the HTTP/JSON or WebSocket binary transport."
          >
            {transportMode === 'binary' ? 'Binary' : 'HTTP'}
          </button>
        </div>
        <button className="bifrost-disconnect-button" onClick={onShowAbout}>
          About
        </button>
        <button className="bifrost-disconnect-button" onClick={onDisconnect}>
          Disconnect
        </button>
      </div>
      <div role="group" aria-label="Editor pane" className="bifrost-header__panes">
        {([
          // 'graphql' opens the data grid editor; labelled "GraphQL" it read as a
          // GraphQL query console (UI-042).
          ['graphql', 'Data'],
          ['sql', 'SQL'],
          ['builder', 'Query builder'],
          ['forms', 'Form builder'],
          ['reports', 'Reports'],
          ['charts', 'Charts'],
          ['pivot', 'Pivot'],
          ['dashboards', 'Dashboards'],
          ['erd', 'ER diagram'],
        ] as const).filter(([pane]) => sqlBridgeAvailable || pane !== 'sql').map(([pane, label]) => (
          <button
            key={pane}
            type="button"
            className="bifrost-pane-button"
            onClick={() => onSelectPane(pane)}
            aria-pressed={editorPane === pane}
          >
            {label}
          </button>
        ))}
      </div>
    </div>
  );
}
