import { dbaCapabilities } from '../dba-bridge';
import { DbaRequestStatus, DbaUnavailableCard } from '../DbaUnavailableCard';
import { useDbaRequest } from '../useDbaRequest';

/**
 * Foundation placeholder for slice D (live recording). The registry already captures
 * bifrostui's own statements; until the slice lands this view only says whether the
 * server side of a recording is available on this connection.
 */
export function RecordingView() {
  const { data, error, loading, reload } = useDbaRequest((signal) => dbaCapabilities({}, { signal }), []);
  const capture = data?.recording.serverCapture;
  return (
    <div className="dba-view">
      <DbaRequestStatus loading={loading} error={error} onRetry={reload} />
      {capture && (capture.unavailable
        ? <DbaUnavailableCard reason={capture.unavailable} title="Server capture" />
        : <p>Server capture is available on this connection.</p>)}
      <DbaUnavailableCard
        title="Recording"
        reason={{ code: 'notImplemented', sentence: 'Recording is not available yet in this build.', remedy: null, feature: 'recording' }}
      />
    </div>
  );
}
