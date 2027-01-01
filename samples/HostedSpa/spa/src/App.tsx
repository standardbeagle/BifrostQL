import { useCallback, useContext } from 'react';
import { Routes, Route, useNavigate } from '@standardbeagle/virtual-router';
import {
  AppShellProvider,
  AppLayout,
  ProtectedRoute,
  useAppMetadata,
  useSession,
} from '@bifrostql/app-shell';
import { BifrostContext } from '@bifrostql/react';
import { Login } from './auth/login';
import { MemberList } from './members/member-list';
import { MemberForm } from './members/member-form';
import { HouseholdForm } from './households/household-form';
import { PlanList } from './membership-plans/plan-list';
import { PlanForm } from './membership-plans/plan-form';
import { MemberPlanAssignment } from './membership-plans/member-plan-assignment';
import { RecordPayment } from './membership-plans/record-payment';
import { EventList } from './events/event-list';
import { EventForm } from './events/event-form';
import { EventRsvps } from './events/event-rsvps';
import { EventCheckin } from './events/event-checkin';
import { UnpaidDuesReport } from './reports/unpaid-dues-report';
import { UpcomingRenewalsReport } from './reports/upcoming-renewals-report';
import { ExpiredMembershipsReport } from './reports/expired-memberships-report';
import { AttendanceByEventReport } from './reports/attendance-by-event-report';
import { AttendanceByMemberReport } from './reports/attendance-by-member-report';
import { EmailSegments } from './segments/email-segments';
import { Dashboard } from './dashboard/dashboard';

/**
 * The entity screens, as nav entries: the overlay key of each and its route. An
 * entry shows when the overlay declares the entity, under the overlay's label.
 */
const ENTITY_NAV_ITEMS = [
  { key: 'main.members', path: '/members' },
  { key: 'main.membership_plans', path: '/plans' },
  { key: 'main.member_memberships', path: '/memberships' },
  { key: 'main.dues_payments', path: '/payments' },
  { key: 'main.events', path: '/events' },
];

/** The screens that are not entities: the dashboard and the reports. */
const SCREEN_NAV_ITEMS = [
  { path: '/dashboard', label: 'Dashboard' },
  { path: '/reports/unpaid-dues', label: 'Unpaid Dues' },
  { path: '/reports/upcoming-renewals', label: 'Upcoming Renewals' },
  { path: '/reports/expired-memberships', label: 'Expired Memberships' },
  { path: '/reports/attendance-by-event', label: 'Attendance by Event' },
  { path: '/reports/attendance-by-member', label: 'Attendance by Member' },
  { path: '/reports/email-segments', label: 'Email Segments' },
];

/**
 * Navigation for the SPA. App-shell's `AppNav` lists an entity only to a session
 * holding a `<entity>.read` permission, which no login of this sample holds, and
 * links it by entity key, which is no route here.
 */
function MembershipNav() {
  const { entities } = useAppMetadata();
  const entityItems = ENTITY_NAV_ITEMS.flatMap(({ key, path }) => {
    const entity = entities[key];
    return entity ? [{ path, label: entity.label ?? key }] : [];
  });

  return (
    <nav aria-label="Application navigation">
      <ul>
        {[...entityItems, ...SCREEN_NAV_ITEMS].map((item) => (
          <li key={item.path}>
            <a href={`#${item.path}`}>{item.label}</a>
          </li>
        ))}
      </ul>
    </nav>
  );
}

/** Conventional path of the local-auth logout endpoint, a same-origin sibling
 * of the GraphQL endpoint — mirrors the `/auth/login` and `/auth/session`
 * derivation used by the login screen and app-shell `SessionProvider`. */
const LOGOUT_PATH = '/auth/logout';

/**
 * Header branding plus a session-aware logout control.
 *
 * Rendered as the {@link AppLayout} `header`. When the session is
 * authenticated, a "Log out" button posts to `/auth/logout` (clearing the auth
 * cookie) and then refreshes the session via {@link useSession}, which flips
 * the app's `ProtectedRoute` gates back to the login screen. The logout URL is
 * derived from the configured GraphQL endpoint the same way the login screen
 * derives `/auth/login`.
 */
function AppHeader() {
  const config = useContext(BifrostContext);
  const { isAuthenticated, refresh } = useSession();

  const handleLogout = async () => {
    if (!config) {
      return;
    }
    const url = new URL(config.endpoint);
    url.pathname = LOGOUT_PATH;
    url.search = '';
    url.hash = '';
    await fetch(url.toString(), {
      method: 'POST',
      credentials: 'include',
    }).catch(() => undefined);
    refresh();
  };

  return (
    <>
      <strong>Membership Manager</strong>
      {isAuthenticated ? (
        <button type="button" onClick={handleLogout}>
          Log out
        </button>
      ) : null}
    </>
  );
}

/**
 * Membership Manager SPA root.
 *
 * Composes the app-shell stack: {@link AppShellProvider} wires `BifrostProvider`
 * (same-origin `/graphql`) and `SessionProvider` (same-origin auth session);
 * {@link AppLayout} provides the chrome with the {@link MembershipNav} links
 * and an {@link AppHeader} carrying the logout control; {@link ProtectedRoute}
 * asks for a signed-in session on every screen but sign-in, redirecting
 * unauthenticated visitors to the `/login` route, which renders {@link Login}.
 * What a signed-in caller may read or write is decided by the server per request.
 * Routing uses `@standardbeagle/virtual-router`, matching the router used
 * elsewhere in this repo's examples.
 */
function App() {
  const navigate = useNavigate();

  // One callback for every gate: each route's `ProtectedRoute` sends an
  // unauthenticated visitor to the same place, and a fresh inline closure per
  // route re-rendered every gate on each render for no benefit.
  const redirectToLogin = useCallback(() => navigate('/login'), [navigate]);

  return (
    <AppShellProvider>
      <AppLayout header={<AppHeader />} nav={<MembershipNav />}>
        <Routes>
          {/*
            The login screen. `ProtectedRoute`'s `onUnauthenticated` redirects
            unauthenticated visitors here from every gated route; the screen
            posts to `/auth/login` and, on success, refreshes the session and
            leaves for `/`. It is intentionally outside `ProtectedRoute` —
            it is the destination for unauthenticated users.
          */}
          <Route path="/login">
            <Login />
          </Route>
          {/*
            The dashboard is the SPA's default landing route: `/` and the
            explicit `/dashboard` path both render the summary cards, in place
            of the former `MemberList` landing. The member roster keeps its own
            `/members` route below.
          */}
          <Route path="/">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <Dashboard />
            </ProtectedRoute>
          </Route>
          <Route path="/dashboard">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <Dashboard />
            </ProtectedRoute>
          </Route>
          <Route path="/members">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <MemberList />
            </ProtectedRoute>
          </Route>
          {/*
            One route covers both detail/edit and create: `MemberForm` reads
            the `:id` param and treats the sentinel value `new` as create mode.
            A separate `/members/new` route is avoided because virtual-router's
            `:id` segment also matches the literal `new`, which would mount the
            form twice.
          */}
          <Route path="/members/:id">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <MemberForm />
            </ProtectedRoute>
          </Route>
          {/*
            Households reuse the single-route-with-`new`-sentinel pattern from
            members: `HouseholdForm` reads `:id` and treats `new` as create
            mode. There is no household list, so there is no nav
            entry for them.
          */}
          <Route path="/households/:id">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <HouseholdForm />
            </ProtectedRoute>
          </Route>
          {/*
            Membership plans reuse the members pattern: a list route plus a
            single `:id`-with-`new`-sentinel form route. `MembershipNav` links it.
          */}
          <Route path="/plans">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <PlanList />
            </ProtectedRoute>
          </Route>
          <Route path="/plans/:id">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <PlanForm />
            </ProtectedRoute>
          </Route>
          {/*
            Member-plan assignment: a single screen listing and creating
            `member_memberships` links. `MembershipNav` links it.
          */}
          <Route path="/memberships">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <MemberPlanAssignment />
            </ProtectedRoute>
          </Route>
          {/*
            Record-payment: a single screen listing recorded `dues_payments`
            and recording new ones against an open `dues_invoices`, advancing
            the linked `member_memberships` status. `MembershipNav` links it.
          */}
          <Route path="/payments">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <RecordPayment />
            </ProtectedRoute>
          </Route>
          {/*
            Events reuse the members pattern: a list route plus a single
            `:id`-with-`new`-sentinel form route. `MembershipNav` links it.
          */}
          <Route path="/events">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <EventList />
            </ProtectedRoute>
          </Route>
          {/*
            Per-event RSVP management. Declared before `/events/:id` so the
            three-segment RSVP path is matched ahead of the two-segment form
            route.
          */}
          <Route path="/events/:id/rsvps">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <EventRsvps />
            </ProtectedRoute>
          </Route>
          {/*
            Per-event attendance check-in. Declared before `/events/:id` so the
            three-segment check-in path is matched ahead of the two-segment
            form route, the same ordering as the RSVP route above.
          */}
          <Route path="/events/:id/check-in">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <EventCheckin />
            </ProtectedRoute>
          </Route>
          <Route path="/events/:id">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <EventForm />
            </ProtectedRoute>
          </Route>
          {/*
            Dues/membership reports: read-only filtered `BifrostTable` views
            over the `dues_invoices` / `member_memberships` entities. They are
            not overlay entities; `MembershipNav` lists them itself.
          */}
          <Route path="/reports/unpaid-dues">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <UnpaidDuesReport />
            </ProtectedRoute>
          </Route>
          <Route path="/reports/upcoming-renewals">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <UpcomingRenewalsReport />
            </ProtectedRoute>
          </Route>
          <Route path="/reports/expired-memberships">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <ExpiredMembershipsReport />
            </ProtectedRoute>
          </Route>
          {/*
            Event-attendance reports: read-only `BifrostTable` views over the
            `main.event_attendance` entity, grouped by event or by member via a
            server-side sort. Like the dues reports, they are not overlay
            entities; `MembershipNav` lists them itself.
          */}
          <Route path="/reports/attendance-by-event">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <AttendanceByEventReport />
            </ProtectedRoute>
          </Route>
          <Route path="/reports/attendance-by-member">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <AttendanceByMemberReport />
            </ProtectedRoute>
          </Route>
          {/*
            Email segments: lists the overlay's declarative `emailSegments`
            audience definitions and renders the matching audience for a
            selected segment via a filtered `BifrostTable`. Definition-and-
            audience only — no sending infrastructure. Like the other reports
            it is not an overlay entity; `MembershipNav` lists it itself.
          */}
          <Route path="/reports/email-segments">
            <ProtectedRoute onUnauthenticated={redirectToLogin}>
              <EmailSegments />
            </ProtectedRoute>
          </Route>
        </Routes>
      </AppLayout>
    </AppShellProvider>
  );
}

export default App;
