import { useMemo } from 'react';
import type { ReactNode } from 'react';
import { useAppMetadata } from '../metadata/use-app-metadata';
import { usePolicy } from '../auth/use-policy';
import type { EntityMetadata } from '../metadata/app-metadata-types';

/**
 * A single resolved navigation entry derived from an app-metadata entity.
 *
 * One {@link NavItem} is produced per entity in the app-metadata overlay that
 * the caller is to be shown. The `key` is the qualified table
 * name (e.g. `dbo.users`); `label` falls back to the key when the entity has no
 * explicit `label`.
 */
export interface NavItem {
  /** Qualified table name of the entity (e.g. `dbo.users`). Stable and unique. */
  key: string;
  /** Human-readable label; the entity `label`, or the `key` when unset. */
  label: string;
  /** Icon hint copied from the entity metadata, if any. */
  icon?: string;
  /** Navigation placement hint copied from the entity metadata, if any. */
  navPlacement?: string;
  /**
   * The permission this entry was gated on, when
   * {@link AppNavProps.permissionFor} named one.
   */
  permission?: string;
}

/**
 * Name the permission required to see an entity's nav entry. It is checked
 * against the server's `_grants` answer for the signed-in caller (roles and
 * permissions alike), the same list {@link import('../routing/protected-route').ProtectedRoute}
 * checks.
 */
export type PermissionResolver = (
  entityKey: string,
  entity: EntityMetadata,
) => string;

/** Props for {@link AppNav}. */
export interface AppNavProps {
  /**
   * Render-prop for the navigation list. Receives the sorted {@link NavItem}s. When omitted, {@link AppNav} renders a default
   * `<nav>` with one `<a>` per item linking to `#/<entityKey>`.
   */
  children?: (items: NavItem[]) => ReactNode;
  /**
   * Require a permission per entity. When omitted, every entity the server
   * serves is listed: `/_app-metadata` already leaves out what the caller may
   * not read.
   */
  permissionFor?: PermissionResolver;
  /** Rendered while the app-metadata overlay is still loading. */
  loadingFallback?: ReactNode;
}

/**
 * Build the sorted list of {@link NavItem}s from the app-metadata overlay,
 * keeping only granted entries when `permissionFor` is given. Items are sorted
 * by `label` for a stable render order.
 */
function buildNavItems(
  entities: Record<string, EntityMetadata>,
  grants: string[],
  permissionFor: PermissionResolver | undefined,
): NavItem[] {
  const granted = new Set(grants);

  return Object.entries(entities)
    .map(
      ([key, entity]): NavItem => ({
        key,
        label: entity.label ?? key,
        icon: entity.icon,
        navPlacement: entity.navPlacement,
        permission: permissionFor?.(key, entity),
      }),
    )
    .filter(
      (item) => item.permission === undefined || granted.has(item.permission),
    )
    .sort((a, b) => a.label.localeCompare(b.label));
}

/**
 * Permission-aware navigation driven by the app-metadata overlay.
 *
 * Lists one entry per entity the server serves in `/_app-metadata`, and with
 * `permissionFor` only those whose permission the server grants the caller. Must be mounted within an
 * {@link import('../app-shell-provider').AppShellProvider} (or an equivalent
 * `BifrostProvider` + `SessionProvider` pair).
 *
 * Consumers can fully control rendering via the `children` render-prop; when
 * omitted, a minimal default `<nav>` is rendered.
 *
 * @example
 * ```tsx
 * <AppNav>
 *   {(items) => (
 *     <ul>
 *       {items.map((i) => (
 *         <li key={i.key}>
 *           <Link to={`/${i.key}`}>{i.label}</Link>
 *         </li>
 *       ))}
 *     </ul>
 *   )}
 * </AppNav>
 * ```
 */
export function AppNav({
  children,
  permissionFor,
  loadingFallback = null,
}: AppNavProps) {
  const { entities, isLoading } = useAppMetadata();
  const policy = usePolicy();
  const { grants } = policy;

  const items = useMemo(
    () => buildNavItems(entities, grants, permissionFor),
    [entities, grants, permissionFor],
  );

  if (isLoading || (permissionFor && policy.isLoading)) {
    return <>{loadingFallback}</>;
  }

  if (children) {
    return <>{children(items)}</>;
  }

  return (
    <nav aria-label="Application navigation">
      <ul>
        {items.map((item) => (
          <li key={item.key}>
            <a href={`#/${item.key}`}>{item.label}</a>
          </li>
        ))}
      </ul>
    </nav>
  );
}
