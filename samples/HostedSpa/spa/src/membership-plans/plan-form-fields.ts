import type { EntityMetadata, FieldMetadata } from '@bifrostql/app-shell';

/**
 * A metadata-driven field descriptor for the membership-plan form / detail view.
 *
 * Produced by {@link buildPlanFormFields}, which combines each field's overlay
 * {@link FieldMetadata} with the caller's admin grant to decide
 * whether the field is shown at all and whether it is editable. Mirrors
 * `buildMemberFormFields` so the plan form stays consistent with the member
 * form screen.
 */
export interface PlanFormField {
  /** Field name (overlay key, used as the GraphQL column name). */
  name: string;
  /** Field-level overlay metadata driving widget selection and presentation. */
  field: FieldMetadata;
  /**
   * `true` when the field is gated behind `visible: false` in the overlay —
   * i.e. an admin-only field (e.g. `tenant_id`). Surfaced so the UI can flag it
   * and tests can assert the permission gate without re-reading metadata.
   */
  adminOnly: boolean;
  /**
   * `true` when the field must not be edited: either the overlay marks it
   * `readOnly`, or it is an admin-only field rendered for a non-admin.
   */
  readOnly: boolean;
}

/**
 * Derive the ordered set of plan-form fields from entity metadata, gated by the
 * current session's permissions.
 *
 * Field order prefers the entity's `displayFields`, then any remaining `fields`
 * in declaration order, so the form layout is entirely overlay-driven rather
 * than hardcoded. A field with `visible: false` in the overlay is *admin-only*
 * (`tenant_id`): omitted entirely unless the caller holds the admin grant;
 * for an admin it is included and flagged `adminOnly`, always read-only.
 *
 * A field the server will not let the caller read is omitted too.
 *
 * @param entity - The `main.membership_plans` entity metadata from the overlay.
 * @param isAdmin - Whether the server grants the caller the admin role.
 * @param readable - The server's answer to whether a column may be read.
 */
export function buildPlanFormFields(
  entity: EntityMetadata,
  isAdmin: boolean,
  readable: (name: string) => boolean = () => true,
): PlanFormField[] {
  const fields: Record<string, FieldMetadata> = entity.fields ?? {};

  const ordered = [
    ...(entity.displayFields ?? []),
    ...Object.keys(fields).filter(
      (name) => !(entity.displayFields ?? []).includes(name),
    ),
  ];

  return ordered
    .map((name): PlanFormField | null => {
      const field = fields[name];
      if (!field) {
        return null;
      }
      if (!readable(name)) {
        return null;
      }
      const adminOnly = field.visible === false;
      if (adminOnly && !isAdmin) {
        return null;
      }
      return {
        name,
        field,
        adminOnly,
        readOnly: adminOnly || field.readOnly === true,
      };
    })
    .filter((entry): entry is PlanFormField => entry !== null);
}
