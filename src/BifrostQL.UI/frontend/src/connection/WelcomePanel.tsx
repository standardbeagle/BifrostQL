import React, { useCallback, useEffect, useState } from 'react';
import { ConnectionInfo, PROVIDERS, VaultServer } from './types';
import { saveRecentConnections, loadRecentConnections } from './recent-connections';
import { fetchHealth } from '../lib/health';
import { quickStartSummary } from './QuickStart';
import { DatabaseIcon } from '../lib/icons';

const formatDate = (dateString: string): string => {
  const date = new Date(dateString);
  const now = new Date();
  const diffMs = now.getTime() - date.getTime();
  const diffMins = Math.floor(diffMs / 60000);
  const diffHours = Math.floor(diffMs / 3600000);
  const diffDays = Math.floor(diffMs / 86400000);

  if (diffMins < 1) return 'Just now';
  if (diffMins < 60) return `${diffMins}m ago`;
  if (diffHours < 24) return `${diffHours}h ago`;
  if (diffDays < 7) return `${diffDays}d ago`;

  return date.toLocaleDateString();
};

function getProviderIcon(provider: string): string {
  const found = PROVIDERS.find((p) => p.id === provider);
  return found ? found.icon : 'D';
}

function getProviderName(provider: string): string {
  const found = PROVIDERS.find((p) => p.id === provider);
  return found ? found.name : provider;
}

interface WelcomePanelProps {
  onConnectClick: () => void;
  onQuickStart: () => void;
  recentConnections?: ConnectionInfo[];
  onSelectRecentConnection?: (connection: ConnectionInfo) => void;
  /** Remove a single recent connection. Required whenever `recentConnections` is supplied. */
  onRemoveRecentConnection?: (id: string) => void;
  onClearRecentConnections?: () => void;
  vaultServers?: VaultServer[];
  onConnectVaultServer?: (name: string) => void;
  onShowAbout?: () => void;
}

export const WelcomePanel: React.FC<WelcomePanelProps> = ({
  onConnectClick,
  onQuickStart,
  recentConnections: externalRecentConnections,
  onSelectRecentConnection,
  onRemoveRecentConnection,
  onClearRecentConnections,
  vaultServers,
  onConnectVaultServer,
  onShowAbout,
}) => {
  const [internalRecentConnections, setInternalRecentConnections] = useState<ConnectionInfo[]>([]);
  const [hoveredId, setHoveredId] = useState<string | null>(null);
  const [version, setVersion] = useState<string | null>(null);

  const recentConnections = externalRecentConnections ?? internalRecentConnections;

  // Pull the real build version from the backend so the footer never shows a
  // stale hardcoded number.
  useEffect(() => {
    let cancelled = false;
    fetchHealth()
      .then((health) => {
        if (!cancelled && health.version) setVersion(health.version);
      })
      .catch(() => { /* footer falls back to no version */ });
    return () => { cancelled = true; };
  }, []);

  useEffect(() => {
    if (externalRecentConnections === undefined) {
      setInternalRecentConnections(loadRecentConnections());
    }
  }, [externalRecentConnections]);

  const handleSelectRecent = useCallback((connection: ConnectionInfo) => {
    onSelectRecentConnection?.(connection);
  }, [onSelectRecentConnection]);

  // When the list is owned by a parent, removal is reported upward and the
  // owner does the single write. This panel must NOT persist the remainder
  // itself: doing so alongside the parent's clear-all callback meant the
  // parent's empty-list write landed second and wiped every recent connection.
  const handleDeleteRecent = useCallback((e: React.MouseEvent, connectionId: string) => {
    e.stopPropagation();
    if (externalRecentConnections !== undefined) {
      onRemoveRecentConnection?.(connectionId);
      return;
    }
    const updated = internalRecentConnections.filter((c) => c.id !== connectionId);
    setInternalRecentConnections(updated);
    saveRecentConnections(updated);
  }, [externalRecentConnections, internalRecentConnections, onRemoveRecentConnection]);

  return (
    <div className="welcome-container">
      <div className="welcome-content">
        <div className="welcome-logo">
          <div className="welcome-logo-icon">BQ</div>
          <h1 className="welcome-title">BifrostQL</h1>
          <p className="welcome-subtitle">
            Explore your SQL databases with GraphQL
          </p>
        </div>

        <div className="welcome-cards">
          {/* A card is a heading and ONE named button, not a button wrapping a
              heading and paragraphs (a ~200-character accessible name, and
              headings inside a button drop out of the outline). The card keeps
              the click handler so a click anywhere still activates; the
              button's own click (mouse, Enter, Space) bubbles to it. */}
          <div
            className={`welcome-card welcome-card--hero${hoveredId === 'try-it' ? ' welcome-card--hover' : ''}`}
            onClick={onQuickStart}
            onMouseEnter={() => setHoveredId('try-it')}
            onMouseLeave={() => setHoveredId(null)}
            data-testid="try-it-card"
          >
            {/* Inline SVG, not a &#9654; glyph: Windows WebView2 gives U+25B6 emoji
                presentation, and background-clip:text cannot clip a color-emoji
                outline — the icon collapsed to a bare gradient square. */}
            <div className="welcome-card__icon welcome-card__icon--hero" aria-hidden="true">
              <svg viewBox="0 0 24 24" width="28" height="28" role="presentation">
                <defs>
                  <linearGradient id="welcome-play-gradient" x1="0" y1="0" x2="1" y2="1">
                    <stop offset="0" style={{ stopColor: 'var(--bifrost-gradient-start)' }} />
                    <stop offset="1" style={{ stopColor: 'var(--bifrost-gradient-end)' }} />
                  </linearGradient>
                </defs>
                <path
                  d="M8 5.5a1 1 0 0 1 1.52-.85l10 6.5a1 1 0 0 1 0 1.7l-10 6.5A1 1 0 0 1 8 18.5v-13Z"
                  fill="url(#welcome-play-gradient)"
                />
              </svg>
            </div>
            <div className="welcome-card__body">
              <h2 className="welcome-card__title">Try It Now</h2>
              <p className="welcome-card__subtitle" id="welcome-try-subtitle">Explore a ready-made database with GraphQL in seconds</p>
              <p className="welcome-card__description">
                {quickStartSummary()} No setup required.
              </p>
              <button
                type="button"
                className="welcome-card__button welcome-card__button--primary welcome-card__action"
                aria-describedby="welcome-try-subtitle"
              >
                Get Started
              </button>
            </div>
          </div>

          <div
            className={`welcome-card welcome-card--secondary${hoveredId === 'connect' ? ' welcome-card--hover' : ''}`}
            onClick={onConnectClick}
            onMouseEnter={() => setHoveredId('connect')}
            onMouseLeave={() => setHoveredId(null)}
            data-testid="connect-card"
          >
            <div className="welcome-card__icon welcome-card__icon--line" aria-hidden="true"><DatabaseIcon size={28} /></div>
            <div className="welcome-card__body">
              <h2 className="welcome-card__title">Connect to Database</h2>
              <p className="welcome-card__subtitle" id="welcome-connect-subtitle">SQL Server, PostgreSQL, MySQL, or SQLite</p>
              <button
                type="button"
                className="welcome-card__button welcome-card__action"
                aria-describedby="welcome-connect-subtitle"
              >
                Connect
              </button>
            </div>
          </div>
        </div>

        {vaultServers && vaultServers.length > 0 && (
          <div className="welcome-vault">
            <h2 className="welcome-recent__header">Saved Servers</h2>
            <div className="welcome-recent__list">
              {vaultServers.map((server) => (
                <div
                  key={`vault-${server.name}`}
                  className={`welcome-recent__item${hoveredId === `vault-${server.name}` ? ' welcome-recent__item--hover' : ''}`}
                  onMouseEnter={() => setHoveredId(`vault-${server.name}`)}
                  onMouseLeave={() => setHoveredId(null)}
                >
                  <button
                    type="button"
                    className="welcome-recent__connect"
                    onClick={() => onConnectVaultServer?.(server.name)}
                    aria-label={`Connect to ${server.name}`}
                  >
                    <span className="welcome-recent__provider-badge">
                      {getProviderIcon(server.provider)}
                    </span>
                    <div className="welcome-recent__info">
                      <span className="welcome-recent__name">
                        {server.name}
                        {server.hasSsh && <span className="welcome-vault__badge" title="SSH tunnel">SSH</span>}
                        {server.source === 'env' && <span className="welcome-vault__badge welcome-vault__badge--env" title="From environment variable">ENV</span>}
                      </span>
                      <span className="welcome-recent__meta">
                        {getProviderName(server.provider)} &middot; {server.host}:{server.port}
                        {server.database ? `/${server.database}` : ''}
                      </span>
                    </div>
                    {server.tags.length > 0 && (
                      <div className="welcome-vault__tags">
                        {server.tags.map((tag) => (
                          <span key={tag} className="welcome-vault__tag">{tag}</span>
                        ))}
                      </div>
                    )}
                  </button>
                </div>
              ))}
            </div>
          </div>
        )}

        {recentConnections.length > 0 && (
          <div className="welcome-recent">
            <h2 className="welcome-recent__header">
              Recent Connections
              {onClearRecentConnections && (
                <button
                  type="button"
                  className="welcome-recent__clear"
                  onClick={() => onClearRecentConnections()}
                >
                  Clear all
                </button>
              )}
            </h2>
            <div className="welcome-recent__list">
              {recentConnections.map((connection) => (
                <div
                  key={connection.id}
                  className={`welcome-recent__item${hoveredId === `recent-${connection.id}` ? ' welcome-recent__item--hover' : ''}`}
                  onMouseEnter={() => setHoveredId(`recent-${connection.id}`)}
                  onMouseLeave={() => setHoveredId(null)}
                >
                  <button
                    type="button"
                    className="welcome-recent__connect"
                    onClick={() => handleSelectRecent(connection)}
                    aria-label={`Connect to ${connection.name}`}
                  >
                    <span className="welcome-recent__provider-badge">
                      {getProviderIcon(connection.provider)}
                    </span>
                    <div className="welcome-recent__info">
                      <span className="welcome-recent__name">{connection.name}</span>
                      <span className="welcome-recent__meta">
                        {getProviderName(connection.provider)} &middot; {connection.server} &middot; {formatDate(connection.connectedAt)}
                      </span>
                    </div>
                  </button>
                  <button
                    type="button"
                    className="welcome-recent__delete"
                    onClick={(e) => handleDeleteRecent(e, connection.id)}
                    aria-label={`Remove ${connection.name}`}
                  >
                    &times;
                  </button>
                </div>
              ))}
            </div>
          </div>
        )}

        <footer className="welcome-footer">
          <p>
            {version ? `BifrostQL v${version}` : 'BifrostQL'} &middot;{' '}
            {onShowAbout && (
              <>
                <button
                  type="button"
                  onClick={onShowAbout}
                  className="welcome-footer__link"
                  style={{ background: 'none', border: 'none', padding: 0, cursor: 'pointer', font: 'inherit' }}
                >
                  About
                </button>
                {' '}&middot;{' '}
              </>
            )}
            <a
              href="https://github.com/standardbeagle/bifrostql"
              target="_blank"
              rel="noopener noreferrer"
              className="welcome-footer__link"
            >
              Documentation
            </a>
          </p>
        </footer>
      </div>
    </div>
  );
};

export default WelcomePanel;
