import { ProfileDropdown } from './profiles/ProfileDropdown';
import { ThemeSwitch } from './ThemeSwitch';
import type { ApiProfile } from './profiles/types';
import type { ConnectionInfo } from './connection';
import type { TransportMode } from './lib/transport';

import { BRIDGE_PANES, EDITOR_PANES, type EditorPane } from './lib/editor-panes';

export type { EditorPane };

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
  /** Opens the whole-database search (Ctrl+K); absent where the desktop bridge is not, which hides the button. */
  onOpenSearch?: () => void;
}

/**
 * The editor view's top bar: brand, active connection name, API-profile picker,
 * GraphQL transport toggle (HTTP/JSON vs binary WebSocket, with a live
 * connection badge), the theme switch (System/Light/Dark), the optional
 * editor-pane switch (desktop-only), and the About/Disconnect actions.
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
  onOpenSearch,
}: EditorHeaderProps) {
  const transportState = transportMode === 'http' ? 'http' : transportConnected ? 'connected' : 'disconnected';
  // Two rows by design: identity and session actions on top, the pane switch
  // below. One row held nine pane buttons beside them, so at 1440px it wrapped
  // wherever it overflowed and left Disconnect alone under the logo.
  const panes = EDITOR_PANES.filter(([pane]) => sqlBridgeAvailable || !BRIDGE_PANES.has(pane));
  return (
    <header className="bifrost-header">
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
        {onOpenSearch && (
          <button type="button" className="bifrost-disconnect-button bifrost-header__search" onClick={onOpenSearch}
            aria-keyshortcuts="Control+K" title="Search every table, column, index, routine and row (Ctrl+K)">
            Search
          </button>
        )}
        <ProfileDropdown
          profiles={apiProfiles}
          activeId={activeProfileId}
          onSelect={onSelectProfile}
          unavailableReason={profilesUnavailable}
        />
        <ThemeSwitch />
        {/* After the theme switch, not first in line: how editor queries
            travel is a diagnostic setting, and it opened the session bar.
            It says what it is ("Transport"), and the status dot shows only
            for the binary WebSocket, the one transport with a connection to
            report; over HTTP it was a grey dot with no meaning (R2-19). */}
        <div className="bifrost-transport-toggle" role="group" aria-label="GraphQL transport">
          <span className="bifrost-transport-toggle__label" aria-hidden="true">Transport</span>
          {transportMode === 'binary' && (
            <span
              className="bifrost-transport-toggle__dot"
              role="img"
              data-state={transportState}
              aria-label={transportState === 'connected' ? 'Binary transport connected' : 'Binary transport disconnected'}
              title={
                transportState === 'connected'
                  ? 'Editor queries route over the binary WebSocket transport (connected)'
                  : 'Binary WebSocket transport disconnected; reconnecting'
              }
            />
          )}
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
        {panes.map(([pane, label]) => (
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
      {/* Below 640 px the button row is hidden and this takes its place: at
          375 px the twelve buttons were an 895 px row scrolled sideways with
          no sign that Assistant and five others were off the edge (H-51). */}
      <div className="bifrost-header__pane-select">
        <select aria-label="Editor pane" value={editorPane} onChange={(event) => onSelectPane(event.target.value as EditorPane)}>
          {panes.map(([pane, label]) => <option key={pane} value={pane}>{label}</option>)}
        </select>
      </div>
    </header>
  );
}

/**
 * The id of a pane's main landmark, the skip link's target. The Data pane's is
 * edit-db's own `<main id="edit-db-main">`; App gives every other pane's
 * `<main>` this id.
 */
export function paneMainId(pane: EditorPane): string {
  return pane === 'graphql' ? 'edit-db-main' : `bifrost-pane-main-${pane}`;
}

/**
 * The editor view's skip link, rendered before the header so it is the page's
 * first Tab stop (it was the 13th, behind the profile picker, the transport
 * toggle, About, Disconnect and nine pane buttons). It focuses the visible
 * pane's main region: the data grid's on the Data pane. A click handler, not a
 * fragment navigation, so the editor's router never sees the hash; the href
 * still names the target's id, which is what makes it a skip link to axe and
 * assistive technology (R2-21: `#main` named no element, so axe reported the
 * link as content outside every landmark on each editor screen).
 */
export function SkipToContent({ pane }: { pane: EditorPane }) {
  const target = paneMainId(pane);
  return (
    <a
      href={`#${target}`}
      className="bifrost-skip-link"
      onClick={(event) => {
        event.preventDefault();
        document.getElementById(target)?.focus();
      }}
    >
      {pane === 'graphql' ? 'Skip to table data' : 'Skip to main content'}
    </a>
  );
}
