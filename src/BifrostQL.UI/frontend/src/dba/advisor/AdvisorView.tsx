import { dbaIndexSuggestions } from '../dba-bridge';
import { DbaRequestStatus, DbaSectionView } from '../DbaUnavailableCard';
import { useDbaRequest } from '../useDbaRequest';

/** Foundation placeholder for slice E (index advisor): level-1 suggestions from the schema alone. */
export function AdvisorView() {
  const { data, error, loading, reload } = useDbaRequest((signal) => dbaIndexSuggestions({ level: 1 }, { signal }), []);
  return (
    <div className="dba-view">
      <DbaRequestStatus loading={loading} error={error} onRetry={reload} />
      {data && (
        <DbaSectionView section={data} title="Index suggestions">
          {(s) => <p>{s.suggestions.length} suggestions, {s.dropCandidates.length} indexes to drop.</p>}
        </DbaSectionView>
      )}
    </div>
  );
}
