import type { ReactNode } from 'react';
import type { DbaSection, DbaUnavailable } from './types';

const HEADINGS: Record<DbaUnavailable['code'], string> = {
  permission: 'Needs a permission',
  extensionMissing: 'Needs an extension',
  featureOff: 'Turned off on this server',
  version: 'Needs a newer version',
  notApplicable: 'Not available for this database',
  buildOption: 'Not built into this server',
  timeout: 'Took too long',
  notImplemented: 'Not available yet',
  readOnly: 'Read-only',
};

export interface DbaUnavailableCardProps {
  reason: DbaUnavailable;
  /** The view or tile this card stands in for ("Top queries"). */
  title?: string;
  /** Extra actions (Retry, Refresh capabilities). */
  actions?: ReactNode;
}

/**
 * What a view shows instead of data when the database cannot give it (spec 3.2): the
 * sentence, and the remedy as copyable text when there is one. A missing permission is
 * information, not a failure, so the card is a `note`, never an `alert`.
 */
export function DbaUnavailableCard({ reason, title, actions }: DbaUnavailableCardProps) {
  return (
    <section role="note" className="dba-unavailable" data-reason={reason.code} aria-label={title ?? HEADINGS[reason.code]}>
      <p className="dba-unavailable__heading">{title ? `${title}: ${HEADINGS[reason.code].toLowerCase()}` : HEADINGS[reason.code]}</p>
      <p className="dba-unavailable__sentence">{reason.sentence}</p>
      {reason.remedy && (
        <>
          <p className="dba-unavailable__remedy-label">To turn it on:</p>
          <pre className="dba-unavailable__remedy"><code>{reason.remedy}</code></pre>
        </>
      )}
      {actions && <div className="dba-unavailable__actions">{actions}</div>}
    </section>
  );
}

/**
 * A request's loading and failure states, for a view built on `useDbaRequest`: a polite
 * status while loading, the error as text with Retry. A transport failure is a real error
 * (role="alert"); a database that cannot answer arrives as a section, not here.
 */
export function DbaRequestStatus({ loading, error, onRetry }: { loading: boolean; error: string | null; onRetry?: () => void }) {
  if (error) {
    return (
      <div className="dba-request-error" role="alert">
        <p>{error}</p>
        {onRetry && <button type="button" className="dba-link-button" onClick={onRetry}>Retry</button>}
      </div>
    );
  }
  return loading ? <p className="dba-loading" role="status">Loading…</p> : null;
}

/**
 * Renders a section: its data through `children`, the unavailable card when it has none,
 * and one line per missing part when it is partial.
 */
export function DbaSectionView<V>({
  section,
  title,
  children,
}: {
  section: DbaSection<V>;
  title?: string;
  children: (data: V) => ReactNode;
}) {
  if (section.status === 'unavailable' || section.data === null) {
    return section.unavailable ? <DbaUnavailableCard reason={section.unavailable} title={title} /> : null;
  }
  return (
    <>
      {section.partial.length > 0 && (
        <ul className="dba-partial" aria-label="Parts not shown">
          {section.partial.map((p, i) => (
            <li key={`${p.code}-${i}`}>{p.sentence}{p.remedy ? ` ${p.remedy}` : ''}</li>
          ))}
        </ul>
      )}
      {children(section.data)}
    </>
  );
}
