import { useId, useState } from "react";
import { ChatHttpError, MAX_CONFIRMATION_REASON_LENGTH, type ConfirmationRequest } from "@bifrostql/react/chat";

/**
 * A plan write the assistant parked for the user's decision (the
 * `examples/chat` card's behaviour): the stream waits until Approve or Deny,
 * or the server's timeout denies it. The stream's own
 * `confirmation-resolved` event says how it ended; a 404 here means it
 * already resolved elsewhere.
 */
export function ConfirmationCard({ request, resolved, onDecide }: { request: ConfirmationRequest; resolved?: { approved: boolean; reason?: string }; onDecide: (approve: boolean, reason?: string) => Promise<void> }) {
  const [reason, setReason] = useState("");
  const [posting, setPosting] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const titleId = useId();
  const reasonId = useId();
  const columns = [...new Set(request.rows.flatMap((row) => Object.keys(row)))];
  const decide = async (approve: boolean) => {
    setPosting(true);
    setError(null);
    try { await onDecide(approve, reason.trim() || undefined); }
    catch (cause) {
      if (cause instanceof ChatHttpError && cause.status === 404) setError("This proposal was already resolved, or it timed out.");
      else { setError(cause instanceof Error ? cause.message : String(cause)); setPosting(false); }
    }
  };
  return <article className="assistant-confirm" aria-labelledby={titleId}>
    <h3 id={titleId}>The assistant proposes: {request.operation} on {request.table}</h3>
    <p>{request.summary}</p>
    {request.rows.length > 0 && <div className="assistant-confirm__rows"><table>
      <thead><tr>{columns.map((column) => <th key={column} scope="col">{column}</th>)}</tr></thead>
      <tbody>{request.rows.map((row, index) => <tr key={index}>{columns.map((column) => <td key={column}>{row[column] === null ? "NULL" : String(row[column] ?? "")}</td>)}</tr>)}</tbody>
    </table></div>}
    {resolved ? <p role="status">{resolved.approved ? "Approved." : `Denied${resolved.reason ? `: ${resolved.reason}` : "."}`}</p> : <>
      <p className="assistant-confirm__parked">The answer is paused until you decide. Nothing is written unless you approve.</p>
      {error && <p role="alert">{error}</p>}
      <div className="assistant-confirm__actions">
        <label htmlFor={reasonId} className="bifrost-sr-only">Reason (optional)</label>
        <input id={reasonId} value={reason} onChange={(event) => setReason(event.target.value)} maxLength={MAX_CONFIRMATION_REASON_LENGTH} placeholder="Reason (optional)" disabled={posting} />
        <button type="button" className="bifrost-btn bifrost-btn--primary" disabled={posting} onClick={() => void decide(true)}>Approve</button>
        <button type="button" className="bifrost-btn" disabled={posting} onClick={() => void decide(false)}>Deny</button>
      </div>
    </>}
  </article>;
}
