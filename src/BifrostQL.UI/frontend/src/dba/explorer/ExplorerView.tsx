import { dbaTreeChildren } from '../dba-bridge';
import { DbaRequestStatus, DbaSectionView } from '../DbaUnavailableCard';
import { useDbaRequest } from '../useDbaRequest';

/**
 * Foundation placeholder for slice A (object tree + space). It asks for the tree's root
 * level and renders whatever section comes back, so the route works end to end before
 * the slice lands.
 */
export function ExplorerView() {
  const { data, error, loading, reload } = useDbaRequest((signal) => dbaTreeChildren({}, { signal }), []);
  return (
    <div className="dba-view">
      <DbaRequestStatus loading={loading} error={error} onRetry={reload} />
      {data && (
        <DbaSectionView section={data} title="Objects">
          {(page) => (
            <ul className="dba-placeholder-list">
              {page.nodes.map((node) => <li key={node.ref.id}>{node.name}</li>)}
            </ul>
          )}
        </DbaSectionView>
      )}
    </div>
  );
}
