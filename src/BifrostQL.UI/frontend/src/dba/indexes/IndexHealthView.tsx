import { dbaIndexHealth } from '../dba-bridge';
import { DbaRequestStatus, DbaSectionView } from '../DbaUnavailableCard';
import { useDbaRequest } from '../useDbaRequest';

/** Foundation placeholder for slice B (index health + maintenance): one quick scan, each section as it comes back. */
export function IndexHealthView() {
  const { data, error, loading, reload } = useDbaRequest((signal) => dbaIndexHealth({ mode: 'quick' }, { signal }), []);
  return (
    <div className="dba-view">
      <DbaRequestStatus loading={loading} error={error} onRetry={reload} />
      {data && (
        <>
          <DbaSectionView section={data.physical} title="Physical health">
            {(set) => <p>{set.rows.length} indexes scanned.</p>}
          </DbaSectionView>
          <DbaSectionView section={data.usage} title="Index usage">
            {(set) => <p>{set.rows.length} indexes with usage counters.</p>}
          </DbaSectionView>
          <DbaSectionView section={data.overlap} title="Overlapping indexes">
            {(groups) => <p>{groups.length} overlapping groups.</p>}
          </DbaSectionView>
        </>
      )}
    </div>
  );
}
