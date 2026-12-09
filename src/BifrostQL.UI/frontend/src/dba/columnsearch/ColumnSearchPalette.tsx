/** Foundation-addendum placeholder for slice G1: the Find-column palette. */
export function ColumnSearchPalette({ open, onClose }: { open: boolean; onClose: () => void }) {
  if (!open) return null;
  return (
    <div role="dialog" aria-label="Find column" className="dba-palette">
      <p role="note">Column search is not implemented yet.</p>
      <button type="button" onClick={onClose}>Close</button>
    </div>
  );
}
