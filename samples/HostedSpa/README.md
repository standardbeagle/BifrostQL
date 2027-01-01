# HostedSpa Sample

A minimal [Vite](https://vitejs.dev/) single-page application and a BifrostQL GraphQL
API served from **one ASP.NET process**. The SPA calls a same-origin `/graphql`
endpoint, so there is no CORS configuration to manage.

## What it shows

- `UseBifrostQL()` exposes the GraphQL endpoint at `/graphql` and a GraphiQL
  playground at `/playground`.
- `UseBifrostSpa()` serves the built SPA assets and adds an `index.html` route
  fallback that does not shadow `/graphql`, `/playground`, `/api`, or `/health`.
- A small SQLite database (`hostedspa-sample.db`) is created and seeded on first
  run, so no external database setup is required.
- The membership-manager authorization guards are metadata lines in
  `appsettings.json`, not endpoint-specific checks — see
  [Authorization guards as metadata](#authorization-guards-as-metadata).

## Running it

The SPA is committed pre-built under `wwwroot/`, so the sample runs as-is. Its
asset names are stable, so rebuilding without source changes leaves the tree clean:

```bash
dotnet run --project samples/HostedSpa --framework net10.0
```

The project targets `net9.0`, `net10.0` and `net11.0`, so `dotnet run` needs `--framework`.

Then open the printed URL (for example `http://localhost:5000`):

- `/` — the SPA, which opens on its sign-in screen. The seeded login is under
  [Authorization guards as metadata](#authorization-guards-as-metadata).
- `/playground` — the GraphiQL playground.
- `/graphql` — the GraphQL endpoint (POST).

## Authorization guards as metadata

`appsettings.json` closes the application with `policy-default: deny` and then opens
exactly one thing per line. An action with no bracket admits every caller, one without
a login included; only `widgets` is declared that way. Every other action names a grant:
`signed-in`, which `Program.cs` gives each login whatever its role, or a permission. Grants are the union of a login's roles (the
`app_users.roles` column) and the permissions `Program.cs` resolves for them through
`AddBifrostGrantResolver` — `officer` carries `members.manage` and `events.manage`,
`finance` carries `dues.manage`, and `admin` carries every permission the catalogue
names. Production apps replace that delegate with a `role_permissions` query and
leave the metadata alone.

| Guard | Metadata line |
|---|---|
| Closed baseline | `:root { ... policy-default: deny; }` |
| Readable without a login | `main.widgets { policy-actions: read }` |
| Rows of the login's own club only, admins included | `main.app_users, main.members, ... { tenant-filter: tenant_id }` |
| List of clubs not served, to admins either | `main.tenants { visibility: hidden }` |
| Operational tables open to every signed-in caller | `main.members, main.member_memberships, ... { policy-actions: read[signed-in],create[signed-in],update[signed-in],delete[signed-in] }` |
| Finance-only deletion of invoices and payments | `main.dues_invoices, main.dues_payments { policy-actions: read[signed-in],create[signed-in],update[signed-in],delete[dues.manage] }` |
| Append-only audit trail | `main.audit_log { policy-actions: read[signed-in],create[signed-in] }` |
| Officer-only content deletion | `main.events { policy-actions: read[signed-in],create[signed-in],update[signed-in],delete[events.manage] }` |
| Finance-only money writes | `main.dues_payments.amount_cents { write-requires: dues.manage }` |
| Masked reads (roles visible to officers, `null` for everyone else) | `main.app_users.roles { read-requires: members.manage; deny-mode: null }` |
| Sign-in table served (`password_hash` never is; `roles` written by `admin` only) | `main.app_users { visibility: visible }` |
| Own-member rows, officers exempt | `main.members { policy-row-scope: user_id = {user_id}; policy-row-scope-exempt: members.manage }` |
| Constrained status | `main.dues_invoices.status { writable-values: open,paid,void }` |
| Self-protected role (admins included) | `main.app_users { ...; policy-self-deny: roles }` |

The sidecar workflow endpoints share the same decisions: each asks the scoped
`IPolicyGate` (awaited from `IPolicyGateAccessor`) before the first write, so a caller the policy refuses gets a `403`
with an empty body up front. The seed ships one login, the first admin
(`admin@riverside-tennis.example` / `ChangeMe!2024`); a caller
without a login can read `widgets` and nothing else, so sign in through
`POST /auth/login` before exercising the rest. `admin` is the policy engine's admin
role, so that login passes every grant, column and row-scope check the metadata
declares — it records payments, deletes events, reads `app_users.roles` and sees
every `members` row. The one line it cannot bypass is `policy-self-deny: roles`.

### Discovery

Each client asks the same GraphQL endpoint before rendering controls:

```graphql
query Discovery {
  _dbSchema { graphQlName allowedActions columns { graphQlName readable writable } }
  _grants
  members { data { member_id _can { update delete } } }
}
```

`_dbSchema` is projected per caller, `_grants` is the caller's own grant set (roles
plus resolved permissions), and `_can` is the effective row capability after the row
scope. For the seeded admin and the three roles the integration tests seed beside it:

| Answer | member | officer | finance | admin |
|---|---|---|---|---|
| `_grants` | `member, signed-in` | `events.manage, members.manage, officer, signed-in` | `dues.manage, finance, signed-in` | `admin, dues.manage, events.manage, members.manage, signed-in` |
| `events.allowedActions` | `read, create, update` | `read, create, update, delete` | `read, create, update` | `read, create, update, delete` |
| `dues_payments.amount_cents.writable` | `false` | `false` | `true` | `true` |
| `app_users.roles.readable` | `false` | `true` | `false` | `true` |
| `app_users.roles.writable` | `false` | `false` | `false` | `true` |
| `members` rows | own row only | every row | own row only | every row |

The server remains authoritative when the client sends the mutation: the projection
shapes the controls, the policy engine decides the write. Without a login, `_dbSchema`
lists `widgets` alone and `_grants` is empty.

## Identity-to-member linking

The Membership Manager schema has two related identity tables: `app_users` holds
login accounts, and `members` holds membership profiles. `members.user_id` is the
FK that links a profile to its login — some members are login accounts, others
(children, prospective members) are not, so `members.user_id` is nullable.

Linking is **explicit and auditable**. It is not a side effect of any CRUD write:
`audit_log` takes no update or delete through the generated GraphQL API, and `members.user_id`
is set only through the sidecar endpoint below.

- **Endpoint** — `POST /workflows/membership/link-identity` with body
  `{ "memberId": <id>, "userId": <id> }`. It is one of the
  `MembershipWorkflowEndpoints` sidecar operations: it orchestrates through
  `IBifrostWorkflowExecutor`, so the `members` update traverses the same GraphQL
  mutation pipeline (and policy engine) as a direct `/graphql` request.
- **Who can link** — the endpoint is policy-gated: a pre-flight
  `PolicyEvaluator` check on the `members` table's `Update` action rejects the
  whole operation up front. Both the member and the `app_users` row must also be
  visible to the caller (tenant-scoped reads) before any write.
- **What is recorded** — on success the endpoint sets `members.user_id` and
  appends exactly one `audit_log` row: `action = member.identity-linked`,
  `actor_user_id` = the authenticated caller, `entity_type = member`,
  `entity_id` = the member id, and a human-readable `summary`. A rejected link
  (unknown member or unknown user) writes nothing.

### Household claim enrichment

The Membership Manager policy epic scopes `households` rows by
`household_id = {household_id}`, so an authenticated caller's user context must
carry a `household_id` claim resolved from their own member row. This is opt-in
on `AddBifrostLocalAuth` via the `MemberTable`, `MemberUserIdColumn`, and
`MemberHouseholdColumn` options: when all three are set, a successful login
resolves the caller's member row and surfaces its `household_id` as an
`AppIdentity` provider claim. The claim is carried through the auth cookie and
projected into the user context by `IdentityContextMapper`, so both the
`members` row-scope (`user_id = {user_id}`) and the `households` row-scope
(`household_id = {household_id}`) resolve end to end. A member with no household
simply carries no `household_id` claim.

## Adding Google / Microsoft 365 login

The sample runs on local DB-backed auth only. Google and Microsoft 365 OIDC login can
be added **purely by configuration** — `Program.cs` wires the OIDC claim mappers only
when an `Oidc` section is present in `appsettings.json`, and that section ships commented
out. To enable it, uncomment the `Oidc` block, supply a real issuer URL, and add the
matching `AddOpenIdConnect` client id/secret.

OIDC logins map to the **same** `AppIdentity` (id, email, tenant, roles) `LocalUserStore`
produces, so the policy engine and tenant filter behave identically — app authorization
semantics are unchanged. See the [Authentication guide](../../site/src/content/docs/guides/authentication.md)
for the full onboarding path and the claim-shape parity guarantee.

## Rebuilding the SPA

The SPA source lives under `spa/`. To change it and rebuild into `wwwroot/`:

```bash
pnpm install
pnpm --sort --filter "membership-manager-spa..." build
```

The filter builds the SPA's workspace dependencies (`@bifrostql/types`,
`@bifrostql/react`, `@bifrostql/app-shell`) first, in dependency order, then the
SPA. Rebuild and commit `wwwroot/` after a change to any of them, not only to
`spa/src`: the bundle inlines them.

For a SPA dev-server workflow with hot reload, run the ASP.NET host (`dotnet run`)
and `pnpm --dir samples/HostedSpa/spa dev` together (after the build above) — the
Vite dev server proxies `/graphql` to the host.

## Project layout

| Path | Purpose |
|------|---------|
| `Program.cs` | ASP.NET host wiring `UseBifrostQL` + `UseBifrostSpa`. |
| `SampleDatabase.cs` | Creates and seeds the SQLite sample database on first run. |
| `appsettings.json` | BifrostQL configuration (SQLite provider, endpoint paths). |
| `spa/` | Vite SPA source. |
| `wwwroot/` | Pre-built SPA assets served by the host. |
