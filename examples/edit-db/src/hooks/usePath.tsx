import React from 'react';
import { useReducer, useContext, useCallback, useMemo, useRef, useState, useLayoutEffect, useEffect, createContext, forwardRef, ReactElement, ReactNode, Children, isValidElement } from 'react';
import { ConfirmDialog } from '../components/confirm-dialog';

interface NavContext {
    path: string;
    history: string[];
    location: number;
}
interface RouteParams {
    [key: string]: string | undefined;
}

interface PathData {
    path: string;
    data: RouteParams;
    hash: string;
    query: string;
}

type RouteContext = PathData;

interface NavigationState extends NavContext {
    navigate: (path: string) => void;
    back: (count?: number) => void;
    forward: (count?: number) => void;
    hasBack: boolean;
}

interface SearchParamsResult {
    search: URLSearchParams;
    hash: string;
}

interface FlatRoute {
    route: string;
    element: ReactElement;
}

interface LinkProps extends React.AnchorHTMLAttributes<HTMLAnchorElement> {
    to: string;
    children?: ReactNode;
}

interface Action<T> {
    type: string;
    payload: T;
}

const defaultState: NavContext = { path: '/', history: [], location: 0 };
const defaultRoute: RouteContext = { path: '*', data: {}, hash: '', query: '' };

type PathDispatchFn = (action: unknown) => void;

const PathContext = createContext(defaultState);
const PathDispatchContext = createContext<PathDispatchFn | null>(null);

/**
 * Asked before every in-editor navigation with the path it would land on and
 * the current one. Returns the sentence to confirm with when the move would
 * lose unsaved work, or null to let it through.
 */
export type NavigationBlocker = (nextPath: string, currentPath: string) => string | null;
const BlockerContext = createContext<((blocker: NavigationBlocker) => () => void) | null>(null);
const RouteContext = createContext<RouteContext>(defaultRoute);

// Plain action creators + reducer (previously redux-actions, dropped to remove
// a runtime dependency for a three-action store).
const navigate = (path: string): Action<string> => ({ type: 'NAVIGATE', payload: path });
const back = (count: number = 1): Action<number> => ({ type: 'BACK', payload: count });
const forward = (count: number = 1): Action<number> => ({ type: 'FORWARD', payload: count });

interface PathMatch extends PathData {
    isMatch: boolean,
    remainer: string,
}

// Cap retained history so a long browsing session can't grow the array without
// bound. 100 entries is far more than the back/forward UI ever surfaces.
const MAX_HISTORY = 100;

function reducer(state: NavContext, action: Action<string> | Action<number>): NavContext {
    switch (action.type) {
        case 'NAVIGATE': {
            let { history } = state;
            const { location } = state;
            if (location > 0) {
                history = history.slice(location);
            }
            return {
                path: combinePaths(state.path, action.payload as string),
                history: [action.payload as string, ...history].slice(0, MAX_HISTORY),
                location: 0,
            };
        }
        case 'BACK': {
            const location = state.location + (action.payload as number);
            const newPath = state.history.at(location);
            if (!newPath) return state;
            return { path: newPath, history: state.history, location };
        }
        case 'FORWARD': {
            const location = state.location - (action.payload as number);
            const newPath = state.history.at(location);
            if (!newPath) return state;
            return { path: newPath, history: state.history, location };
        }
        default:
            return state;
    }
}

export function usePath(): string {
    const pathState = useContext(PathContext) as NavContext;
    return pathState.path;
}

export function useHistory(): string[] {
    const pathState = useContext(PathContext) as NavContext;
    return pathState.history;
}

export function useNavigate(): (url: string) => void {
    const dispatch = useContext(PathDispatchContext);
    // Stable across renders. A fresh closure every render propagates through every
    // useCallback that depends on it (useDataTable's syncFiltersToUrl, and the
    // handlers built on that), defeating their memoization and, downstream, the
    // query-variables memo whose identity keys the data query.
    return useCallback((path: string) => dispatch?.(navigate(path)), [dispatch]);
}

export function useNavigation(): NavigationState {
    const dispatch = useContext(PathDispatchContext);
    const pathState = useContext(PathContext);
    return useMemo(() => ({
        navigate: (path: string) => dispatch?.(navigate(path)),
        back: (count: number = 1) => dispatch?.(back(count)),
        forward: (count: number = 1) => dispatch?.(forward(count)),
        hasBack: pathState.location < pathState.history.length - 1,
        ...pathState
    }), [dispatch, pathState]);
}

export function useParams<T extends RouteParams = RouteParams>(): T {
    return useContext(RouteContext).data as T;
}

export function useSearchParams(): SearchParamsResult {
    const { query, hash } = useContext(RouteContext);
    // A new URLSearchParams (and a new wrapper object) every render is a fresh
    // identity for every consumer that memoizes on it. Key the memo on the query
    // STRING, which is the only thing the parse depends on.
    return useMemo(() => ({ search: new URLSearchParams(query), hash }), [query, hash]);
}

/**
 * Holds navigation while unsaved work would be lost: a component with staged
 * edits registers a blocker, and a navigate/back/forward it blocks waits on a
 * "Discard unsaved changes?" confirm instead of happening. The blocker is read
 * at navigation time, so pass a stable function that reads current state.
 */
export function useNavigationBlocker(blocker: NavigationBlocker): void {
    const register = useContext(BlockerContext);
    useEffect(() => register?.(blocker), [register, blocker]);
}

export function PathProvider({ path, children }: { path: string, children: ReactNode }) {
    const initialState = path ? { path: path, history: [], location: 0 } : defaultState;
    const [state, rawDispatch] = useReducer(reducer as React.Reducer<NavContext, unknown>, initialState);

    // Every navigation goes through the registered blockers first (UI-003: a
    // sidebar table switch dropped staged grid edits without a word).
    const stateRef = useRef(state);
    useLayoutEffect(() => { stateRef.current = state; }, [state]);
    const blockers = useRef(new Set<NavigationBlocker>());
    const register = useCallback((blocker: NavigationBlocker) => {
        blockers.current.add(blocker);
        return () => { blockers.current.delete(blocker); };
    }, []);
    const [held, setHeld] = useState<{ action: unknown; message: string } | null>(null);
    const dispatch = useCallback((action: unknown) => {
        const current = stateRef.current;
        const next = reducer(current, action as Action<string> | Action<number>).path;
        if (next !== current.path) {
            for (const blocker of blockers.current) {
                const message = blocker(next, current.path);
                if (message) {
                    setHeld({ action, message });
                    return;
                }
            }
        }
        rawDispatch(action);
    }, []);

    return (
        <PathContext.Provider value={state}>
            <PathDispatchContext.Provider value={dispatch}>
                <BlockerContext.Provider value={register}>
                    <RouteContext.Provider value={defaultRoute}>
                        {children}
                    </RouteContext.Provider>
                    <ConfirmDialog
                        open={held !== null}
                        onOpenChange={(open) => { if (!open) setHeld(null); }}
                        title="Discard unsaved changes?"
                        description={<p>{held?.message}</p>}
                        confirmLabel="Discard"
                        cancelLabel="Keep editing"
                        variant="destructive"
                        onConfirm={() => {
                            const action = held?.action;
                            setHeld(null);
                            if (action) rawDispatch(action);
                        }}
                    />
                </BlockerContext.Provider>
            </PathDispatchContext.Provider>
        </PathContext.Provider>
    );
}

/** The table segment of an editor path (`/orders/7?x=1` → `orders`). */
export function tableSegmentOf(path: string): string {
    return path.split(/[?#]/)[0].split('/').filter((s) => s !== '')[0] ?? '';
}

export const Link = forwardRef<HTMLAnchorElement, LinkProps>(({ to, children, ...rest }, ref) => {
    const navigate = useNavigate();

    const handleClick = (event: React.MouseEvent<HTMLAnchorElement, MouseEvent>) => {
        if (!event.defaultPrevented) event.preventDefault();
        navigate(to);
    }

    return <a {...rest}
        href={to}
        ref={ref}
        onClick={handleClick} >
        {children}
    </a>;
});

export function Routes({ children }: { children: ReactNode }) {
    const routeContext = useContext(RouteContext);
    const pathContext = useContext(PathContext);
    const flat = flatRoutes(children, routeContext.path);
    const best = selectRoute(flat.map(f => f.route), pathContext.path);
    if (!best) return <></>;
    const element = flat.find(f => f.route === best.route)!.element;
    return <RouteContext.Provider value={{ ...best.match }}>{element}</RouteContext.Provider>;
}

/** Higher = more specific: literal segments rank above `:param`, which ranks above `*`. */
export function routeSpecificity(route: string): number {
    let score = 0;
    for (const seg of route.split('/')) {
        if (seg === '' || seg === '*') continue;
        score += seg.startsWith(':') ? 1 : 100;
    }
    return score;
}

/**
 * Picks the single most-specific matching route for a path. When several
 * same-length routes match (a literal segment vs a `:param` at the same
 * position, e.g. `/:table/edit` vs `/:table/:id` for "/users/edit"), the
 * literal route wins so a route keyword like "edit" is never captured as an
 * `:id` and fired off as a bogus get-by-id ($id="edit"). Ties keep declaration
 * order.
 */
export function selectRoute(routePaths: string[], path: string): { route: string; match: PathMatch } | null {
    let best: { route: string; match: PathMatch } | null = null;
    for (const route of routePaths) {
        const match = matchPath(route, path);
        if (!match.isMatch) continue;
        if (best === null || routeSpecificity(route) > routeSpecificity(best.route))
            best = { route, match };
    }
    return best;
}

export function Route(_props: { path: string, element: ReactElement }): ReactElement {
    return <></>;
}

function flatRoutes(children: ReactNode, base: string): FlatRoute[] {
    const result: FlatRoute[] = [];
    Children.map(children, (element) => {
        if (!isValidElement(element)) return;

        if (element.type === React.Fragment) {
            result.push(...flatRoutes(element.props.children, base));
            return;
        }

        const props = element.props as { path: string; element: ReactElement };
        result.push({
            route: combineRoutes(base, props.path),
            element: props.element
        });
        return element;
    });
    return result;
}

export const combinePaths = (current: string, newPath: string): string => {
    if (newPath.startsWith('/')) return newPath;
    if (newPath.startsWith('?')) {
        const [currentBase] = current?.split('?') ?? [""];
        return currentBase + newPath;
    }
    let up = 0;
    const segments = newPath.split('/').filter(s => s !== "");
    while (segments.length > 0 && (segments[0] === '.' || segments[0] === '..')) {
        const segment = segments.shift();
        if (segment == '..') ++up;
    }
    return mergePaths(current, segments.join('/'), up);
}

// Build the result from one flat segment list and join once. Interpolating the
// two sides into `/${a}/${b}` emits an empty segment whenever either side is
// empty: '..' off a one-deep path gave '//' and '..' off a two-deep path gave a
// trailing '/orders/'. The host app feeds this straight to history.pushState(),
// where a leading '//' is a protocol-relative URL and throws SecurityError.
const mergePaths = (current: string, newPath: string, ups: number): string => {
    const currentSegments = current.split('/').filter(s => s !== "");
    const newSegments = newPath.split('/').filter(s => s !== "");
    // Clamp: climbing past the root lands on the root, it does not wrap.
    const kept = currentSegments.slice(0, Math.max(0, currentSegments.length - ups));
    return `/${[...kept, ...newSegments].join('/')}`;
}

const combineRoutes = (base: string, child: string): string => {
    const baseSegments = base.split('/').filter(s => s !== "");
    const childSegments = child.split('/').filter(s => s !== "");
    if (baseSegments.length > 0 && baseSegments.at(-1) === "*") baseSegments.pop();
    if (baseSegments.length === 0)
        return `/${childSegments.join('/')}`;
    return `/${baseSegments.join('/')}/${childSegments.join('/')}`;
}

export const matchPath = (route: string, path: string): PathMatch => {
    let routeSegments = route.split('/');
    let pathSegments = path.split('/');
    if (routeSegments.at(-1) === "")
        routeSegments = routeSegments.slice(0, -1);
    if (pathSegments.at(-1) === "")
        pathSegments = pathSegments.slice(0, -1);
    // A query or hash after a trailing slash ("/?filter=x", "/users/?x") is its
    // own segment with no path in it. It used to count as one: "/?x" matched
    // neither "/" nor "/:table", and the Data pane rendered nothing (H-35).
    let trailing = "";
    if (pathSegments.length > 1 && /^[?#]/.test(pathSegments.at(-1)!)) {
        trailing = pathSegments.at(-1)!;
        pathSegments = pathSegments.slice(0, -1);
    }
    if (routeSegments.length > pathSegments.length)
        return { isMatch: false, remainer: "", data: {}, query: "", hash: "", path: "" };
    if (routeSegments.length < pathSegments.length && routeSegments.at(-1) !== "*")
        return { isMatch: false, remainer: "", data: {}, query: "", hash: "", path: "" };
    const data: RouteParams = {};
    let query: string = "";
    let hash: string = "";
    for (let i = 0; i < routeSegments.length; ++i) {
        const routeSegment = routeSegments[i];
        const pathSegment = pathSegments[i];
        const sections = [...pathSegment.matchAll(/([?#]?)((?:(?![?#]).)*)/g)];
        const pathSection = sections?.find(s => s[1] === "")?.[2] ?? "";
        query = sections?.find(s => s[1] === "?")?.[2] ?? "";
        hash = sections?.find(s => s[1] === "#")?.[2] ?? "";
        if (routeSegment.startsWith(':') && pathSection && pathSection !== "") {
            data[routeSegment.substring(1)] = pathSection;
            continue;
        }
        if (routeSegment === "*") {
            // '*' captures the rest of the path. Use slice (never splice) so the
            // caller's pathSegments array is not mutated, and take the tail FROM
            // i (the part the wildcard matches) rather than the already-matched
            // prefix. Re-parse the tail's query/hash the same way the per-segment
            // loop does, so a trailing "?query#hash" after the wildcard survives.
            const rest = pathSegments.slice(i).join('/');
            const restSections = [...rest.matchAll(/([?#]?)((?:(?![?#]).)*)/g)];
            return {
                isMatch: true,
                data,
                remainer: restSections.find(s => s[1] === "")?.[2] ?? "",
                query: restSections.find(s => s[1] === "?")?.[2] ?? "",
                hash: restSections.find(s => s[1] === "#")?.[2] ?? "",
                path: pathSegments.slice(0, i).join('/'),
            };
        }
        if (routeSegment !== pathSection)
            return { isMatch: false, data: {}, remainer: "", query: "", hash: "", path: "" };
    }
    if (trailing !== "") {
        const sections = [...trailing.matchAll(/([?#]?)((?:(?![?#]).)*)/g)];
        query = sections.find(s => s[1] === "?")?.[2] ?? "";
        hash = sections.find(s => s[1] === "#")?.[2] ?? "";
    }

    return { isMatch: true, remainer: "", data, query, hash, path: path?.split("?")?.[0] ?? "" };
}

