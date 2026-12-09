import { dbaTopQueries } from '../dba-bridge';
import { DbaRequestStatus, DbaSectionView } from '../DbaUnavailableCard';
import { useDbaRequest } from '../useDbaRequest';

/** Foundation placeholder for slice C (query analysis + plans): the plan cache's top queries by CPU. */
export function QueriesView() {
  const { data, error, loading, reload } = useDbaRequest((signal) => dbaTopQueries({ source: 'cache', orderBy: 'cpu' }, { signal }), []);
  return (
    <div className="dba-view">
      <DbaRequestStatus loading={loading} error={error} onRetry={reload} />
      {data && (
        <DbaSectionView section={data} title="Top queries">
          {(top) => (
            <ul className="dba-placeholder-list">
              {top.rows.map((q) => <li key={q.queryRef}>{q.textPreview}</li>)}
            </ul>
          )}
        </DbaSectionView>
      )}
    </div>
  );
}
