import type { SavedObject } from "@standardbeagle/edit-db";
import { QueryBuilderPane, type QueryBuilderPaneProps } from "./QueryBuilderPane";
import { SavedQueryList } from "./SavedQueryList";

export interface QueryBuilderWorkspaceProps extends QueryBuilderPaneProps {
  /** Id of the saved query open in the builder, highlighted in the list. */
  activeId: string | null;
  /** Bumped after a save/rename/delete so the list refetches. */
  reloadToken: number;
  /** A saved query picked in the list. */
  onOpenSaved: (query: SavedObject) => void;
}

/**
 * The Query builder pane: the saved-query list beside the builder. The row is a
 * .bifrost-split (app.css), so below 640 px the list goes above the builder
 * instead of taking 200 px of a 375 px window beside it.
 */
export function QueryBuilderWorkspace({ activeId, reloadToken, onOpenSaved, ...builder }: QueryBuilderWorkspaceProps) {
  return (
    <div className="bifrost-split">
      <SavedQueryList activeId={activeId} reloadToken={reloadToken} onOpen={onOpenSaved} />
      <QueryBuilderPane {...builder} />
    </div>
  );
}
