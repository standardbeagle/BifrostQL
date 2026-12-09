import { dbaMonitorSnapshot } from '../dba-bridge';
import { DbaRequestStatus, DbaSectionView } from '../DbaUnavailableCard';
import { useDbaRequest } from '../useDbaRequest';

/**
 * Foundation placeholder for slice F (monitor): one snapshot, one card per section. The
 * slice turns this into a `usePolling` loop with deltas and rates.
 */
export function MonitorView() {
  const { data, error, loading, reload } = useDbaRequest((signal) => dbaMonitorSnapshot({}, { signal }), []);
  return (
    <div className="dba-view">
      <DbaRequestStatus loading={loading} error={error} onRetry={reload} />
      {data && (
        <div className="dba-tiles">
          {Object.entries(data.sections).map(([name, section]) => (
            <DbaSectionView key={name} section={section} title={name}>
              {(tile) => <p>{tile.rows.length} rows.</p>}
            </DbaSectionView>
          ))}
        </div>
      )}
    </div>
  );
}
