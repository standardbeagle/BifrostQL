import { useMemo, useState } from 'react';
import {
  FieldControl,
  useAppMetadata,
  useSession,
} from '@bifrostql/app-shell';
import {
  useBifrostQuery,
  useBifrostMutation,
  buildInsertMutation,
} from '@bifrostql/react';
import { useWriteFeedback, WriteFeedbackRegion } from '../common/write-feedback';
import { useTable, withTables } from '../common/tables';
import { insertDetail, rowId } from '../common/rows';
import type { Row } from '../common/rows';

/** Qualified entity key of the member_memberships link entity in the overlay. */
const MEMBER_MEMBERSHIPS_ENTITY_KEY = 'main.member_memberships';

/** Qualified entity key of the members entity, an fk-lookup target. */
const MEMBERS_ENTITY_KEY = 'main.members';

/** Qualified entity key of the membership_plans entity, an fk-lookup target. */
const PLANS_ENTITY_KEY = 'main.membership_plans';

/**
 * Status vocabulary for the membership `status` select. The overlay declares
 * the field as a `select` but carries no enum option set, so the vocabulary is
 * supplied here. New assignments default to `active`.
 */
const MEMBERSHIP_STATUSES = ['active', 'lapsed', 'cancelled'];

/**
 * Member-to-plan assignment screen.
 *
 * Lists every `main.member_memberships` row, resolving each `member_id` and
 * `plan_id` to display names via the `main.members` / `main.membership_plans`
 * entities — raw FK ids are never shown or typed. Creating an assignment uses
 * {@link FieldControl} `fk-lookup` `<select>`s over candidate members and
 * active plans, plus a `start_date` datepicker (the initial renewal date) and a
 * `status` select, so a new membership is created entirely by selection.
 * Writing routes through an insert mutation on `member_memberships`. The
 * assigning controls are shown when the server lets the caller create one.
 *
 * Must be mounted within an `AppShellProvider`, inside `AppLayout` / `ProtectedRoute`.
 */
function MemberPlanAssignmentScreen() {
  const { entities, isLoading: metadataLoading, isError, error } =
    useAppMetadata();
  const tenantId = useSession().identity?.tenantId;



  const membershipEntity = entities[MEMBER_MEMBERSHIPS_ENTITY_KEY];
  const assignments = useTable(MEMBER_MEMBERSHIPS_ENTITY_KEY);
  const membershipQueryName = assignments.name;
  const memberTable = useTable(MEMBERS_ENTITY_KEY);
  const membersQueryName = memberTable.name;
  const planTable = useTable(PLANS_ENTITY_KEY);
  const plansQueryName = planTable.name;

  // Existing assignments.
  const membershipsQuery = useBifrostQuery<Row[]>(membershipQueryName, {
    fields: [
      ...assignments.keys,
      'member_id',
      'plan_id',
      'start_date',
      'end_date',
      'status',
    ],
  });
  const memberships = membershipsQuery.data ?? [];

  // Candidate members for the fk-lookup select.
  const membersQuery = useBifrostQuery<Array<Record<string, unknown>>>(
    membersQueryName,
    { fields: [...memberTable.keys, 'first_name', 'last_name'] },
  );
  const members = useMemo(
    () => membersQuery.data ?? [],
    [membersQuery.data],
  );

  // Candidate plans for the fk-lookup select. Only active plans can be
  // assigned, mirroring the overlay's `is_active = 1` default grid filter.
  const plansQuery = useBifrostQuery<Array<Record<string, unknown>>>(
    plansQueryName,
    {
      fields: [...planTable.keys, 'name'],
      filter: { is_active: { _eq: planTable.value('is_active', true) } },
    },
  );
  const plans = useMemo(() => plansQuery.data ?? [], [plansQuery.data]);

  const memberLabel = (memberId: unknown) => {
    const member = members.find(
      (m) => rowId(memberTable, m) === String(memberId),
    );
    if (!member) {
      return String(memberId ?? '');
    }
    return [member.first_name, member.last_name]
      .filter((v) => v != null)
      .join(' ');
  };

  const planLabel = (planId: unknown) => {
    const plan = plans.find((p) => rowId(planTable, p) === String(planId));
    return plan ? String(plan.name) : String(planId ?? '');
  };

  const memberOptions = useMemo(
    () =>
      members.map((m) => ({
        key: rowId(memberTable, m),
        label: [m.first_name, m.last_name].filter((v) => v != null).join(' '),
      })),
    [members, memberTable],
  );
  const planOptions = useMemo(
    () =>
      plans.map((p) => ({
        key: rowId(planTable, p),
        label: String(p.name),
      })),
    [plans, planTable],
  );

  const insert = useBifrostMutation(
    buildInsertMutation(membershipQueryName),
    { invalidateQueries: [membershipQueryName] },
  );

  // Assign-form state.
  const [newMemberId, setNewMemberId] = useState<unknown>('');
  const [newPlanId, setNewPlanId] = useState<unknown>('');
  const [newStartDate, setNewStartDate] = useState<unknown>('');
  const [newStatus, setNewStatus] = useState<unknown>('active');

  const feedback = useWriteFeedback();
  const canAssign = assignments.can('create');

  const handleAssign = async () => {
    if (!canAssign) {
      return;
    }
    const assigned = await feedback.run(
      async () => {
        if (!newMemberId || !newPlanId || !newStartDate) {
          throw new Error('Choose a member, a plan and a start date.');
        }
        return insert.mutateAsync({
          detail: insertDetail(
            assignments,
            {
              member_id: newMemberId,
              plan_id: newPlanId,
              start_date: newStartDate,
              status: newStatus,
            },
            tenantId,
          ),
        });
      },
      'Plan assigned.',
    );
    // A rejected insert leaves the selection in place so it can be retried.
    if (!assigned) {
      return;
    }
    setNewMemberId('');
    setNewPlanId('');
    setNewStartDate('');
    setNewStatus('active');
  };

  if (metadataLoading) {
    return <p data-testid="member-plan-assignment-loading">Loading…</p>;
  }

  if (isError) {
    return (
      <p role="alert" data-testid="member-plan-assignment-error">
        Failed to load app metadata: {error?.message}
      </p>
    );
  }

  if (!membershipEntity) {
    return (
      <p role="alert" data-testid="member-plan-assignment-missing">
        The member_memberships entity is not declared in the app-metadata
        overlay.
      </p>
    );
  }

  return (
    <section data-testid="member-plan-assignment">
      <h2>{membershipEntity.label ?? 'Member Memberships'}</h2>

      <WriteFeedbackRegion
        feedback={feedback}
        testId="member-plan-assignment-write"
      />

      <ul data-testid="member-plan-assignment-list">
        {memberships.map((membership) => {
          const id = rowId(assignments, membership);
          return (
            <li key={id} data-testid={`member-plan-assignment-${id}`}>
              <span>{memberLabel(membership.member_id)}</span>
              {' — '}
              <span>{planLabel(membership.plan_id)}</span>
              {' — '}
              <span>{String(membership.start_date ?? '')}</span>
              {' — '}
              <span>{String(membership.status ?? '')}</span>
            </li>
          );
        })}
      </ul>

      {canAssign ? (
        <div data-testid="member-plan-assignment-add">
          <FieldControl
            name="member_id"
            field={membershipEntity.fields?.member_id}
            label="member_id"
            value={newMemberId}
            fkOptions={memberOptions}
            fkTargetEntity={MEMBERS_ENTITY_KEY}
            onChange={(value) => setNewMemberId(value)}
          />
          <FieldControl
            name="plan_id"
            field={membershipEntity.fields?.plan_id}
            label="plan_id"
            value={newPlanId}
            fkOptions={planOptions}
            fkTargetEntity={PLANS_ENTITY_KEY}
            onChange={(value) => setNewPlanId(value)}
          />
          <FieldControl
            name="start_date"
            field={membershipEntity.fields?.start_date}
            label="start_date"
            value={newStartDate}
            onChange={(value) => setNewStartDate(value)}
          />
          <FieldControl
            name="status"
            field={membershipEntity.fields?.status}
            label="status"
            value={newStatus}
            enumOptions={MEMBERSHIP_STATUSES}
            onChange={(value) => setNewStatus(value)}
          />
          <button
            type="button"
            onClick={() => {
              void handleAssign();
            }}
          >
            Assign plan
          </button>
        </div>
      ) : null}
    </section>
  );
}

export const MemberPlanAssignment = withTables(MemberPlanAssignmentScreen);
