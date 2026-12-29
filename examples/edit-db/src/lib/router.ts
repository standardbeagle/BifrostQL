// edit-db's routing is @standardbeagle/virtual-router. This module is where edit-db's three choices about
// it live, so the rest of the editor imports its router from one place:
//
// - Routes renders the one most specific route (match="best"): '/:table/edit' is the add form, never a
//   row whose id is "edit".
// - useParams gives parameters as written (useRawParams): a row id carries its own encoding (escaped key
//   parts joined with '::', lib/row-id.ts), which a decode before the split would break.
// - usePath is the whole location, query and hash included: the grid's filters live in the query, and
//   onLocate hands the location to the host.
import { createElement, type ComponentProps, type ReactElement } from 'react';
import {
    Routes as RouterRoutes,
    useNavigation,
    useRawParams,
} from '@standardbeagle/virtual-router';

export {
    Link,
    PathProvider,
    Route,
    useBlockedNavigation,
    useNavigate,
    useNavigation,
    useNavigationBlocker,
    useSearchParams,
} from '@standardbeagle/virtual-router';
export type { BlockedNavigation, NavigationBlocker } from '@standardbeagle/virtual-router';

/** The router's parameter map; the package does not export its name. */
type RouteParams = ReturnType<typeof useRawParams>;

export function Routes(props: Omit<ComponentProps<typeof RouterRoutes>, 'match'>): ReactElement {
    return createElement(RouterRoutes, { ...props, match: 'best' });
}

export function useParams<T extends RouteParams = RouteParams>(): T {
    return useRawParams<T>();
}

export function usePath(): string {
    return useNavigation().path;
}

/** The table segment of an editor path (`/orders/7?x=1` → `orders`). */
export function tableSegmentOf(path: string): string {
    return path.split(/[?#]/)[0].split('/').filter((s) => s !== '')[0] ?? '';
}
