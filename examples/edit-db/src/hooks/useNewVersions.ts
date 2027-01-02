import { useCallback, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { concurrencyTokenOf } from '../lib/concurrency-token';
import { rereadShownRows } from '../lib/invalidate';
import { useEditorCacheScope } from '../lib/query-keys';
import type { Table } from '../types/schema';

/**
 * Holds a save open until the rows on screen carry their new versions. An edit begun on the old
 * ones would be refused as if somebody else had changed the row. A table without a version
 * column does not wait.
 */
export function useNewVersions(table: Table) {
    const queryClient = useQueryClient();
    const scope = useEditorCacheScope();
    const [isWaiting, setIsWaiting] = useState(false);
    const hasToken = concurrencyTokenOf(table) !== undefined;
    const waitForNewVersions = useCallback(async () => {
        if (!hasToken) return;
        setIsWaiting(true);
        try {
            await rereadShownRows(queryClient, scope, { joinRunning: true });
        } finally {
            setIsWaiting(false);
        }
    }, [hasToken, queryClient, scope]);
    return { isWaiting, waitForNewVersions };
}
