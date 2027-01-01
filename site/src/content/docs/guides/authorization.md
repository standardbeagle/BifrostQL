---
title: "BifrostQL Authorization: Row Scope and Column Permissions"
description: "Set table actions, limit rows to the caller and mask sensitive columns with BifrostQL metadata. Check effective grants before issuing a query or mutation."
---

Authorization policies decide what an authenticated caller may do. You declare them in
`BifrostQL:Metadata`, and one policy evaluator enforces them on table reads, mutations,
`_dbSchema`, and protocol-adapter schema catalogs across GraphQL, MCP, pgwire, gRPC,
OData, and S3. Two surfaces sit outside table policies: the opt-in `_rawQuery` field uses
its own role check (`raw-sql-role`, default `bifrost-raw-sql`) and read-only executor,
and host-written HTTP endpoints must opt into enforcement by calling `IPolicyGateAccessor`
or routing through the protected data path.

Authentication and authorization are separate jobs here.
[Authentication](/BifrostQL/guides/authentication/) establishes *who* the caller is and
projects it into a user context. This guide covers what that identity is then allowed to
touch.

The default is `allow`: a table with no `policy-*` metadata is unrestricted. For production,
prefer `:root { policy-default: deny }`; undeclared tables then deny all actions and disappear
from per-caller schema descriptions. Selector rules count as declarations, so a rule such
as `public.*|has(account_id) { policy-actions: read,create,update,delete }` can establish the
common default and individual tables can narrow it.

Rules live in the `BifrostQL:Metadata` string array in `appsettings.json` (see
[Metadata rule syntax](/BifrostQL/reference/configuration/#metadata-rule-syntax)). A minimal
closed-by-default policy takes three lines:

```json
{
  "BifrostQL": {
    "Path": "/graphql",
    "Metadata": [
      ":root { policy-default: deny }",
      "main.orders { policy-actions: read,update }",
      "main.orders.cost_cents { read-requires: finance.view }"
    ]
  }
}
```

With those rules in place, an authenticated caller without `finance.view` can read
`orders` (with `cost_cents` returned as `null`), while querying any undeclared table or
deleting from `orders` fails with `ACCESS_DENIED`:

```json
{
  "data": { "orders": null },
  "errors": [
    {
      "message": "Access denied by authorization policy.",
      "extensions": { "code": "ACCESS_DENIED" }
    }
  ]
}
```

## Grants

**Grants** are the case-insensitive union of the caller's roles and permissions.
Every `-roles` policy key accepts any grant, so a permission can satisfy these
keys exactly like a role.

## Declare a policy

```text
main.orders { policy-actions: read,update }
main.orders { policy-read-deny: secret }
main.orders { policy-write-deny: secret }
main.documents { policy-read-deny: body }
```

Every policy key used in this guide is listed below; see the
[Policy metadata key reference](/BifrostQL/reference/metadata-keys/#policy) for the full
generated allow-list.

| Key | Scope | Value syntax | Default / when omitted |
|---|---|---|---|
| `policy-default` | `:root`, table | `allow` \| `deny` | `allow`; undeclared tables are unrestricted. On `:root`, `deny` applies to every table and cannot be overridden to `allow` on a table. |
| `policy-admin-role` | `:root` | Single role name | None; no role bypasses policy grants. |
| `policy-actions` | table | Comma list of `read`, `create`, `update`, `delete`, each optionally followed by `[grant,...]` | Empty allow-list; if any other policy key is set on the table, every non-admin action is denied. |
| `policy-read-deny` | table | Comma list of column names | None; all columns are readable unless another rule restricts them. |
| `policy-read-deny-roles` | table | Comma list of grants | Applies `policy-read-deny` to every non-admin caller. |
| `policy-write-deny` | table | Comma list of column names | None; all columns are writable unless another rule restricts them. |
| `policy-write-deny-roles` | table | Comma list of grants | Applies `policy-write-deny` to every non-admin caller. |
| `read-requires` | column | Comma list of grants (any one satisfies) | None; no read grant is required. Default `deny-mode` is `null`. |
| `write-requires` | column | Comma list of grants (any one satisfies) | None; no write grant is required. |
| `write-requires-message` | column | One sentence | None; a `write-requires` refusal answers the generic column-write denial. |
| `deny-mode` | table, column | `null` \| `refuse` | `null` for `read-requires`, `refuse` for `policy-read-deny`. Column overrides table. |
| `writable-values` | column | Comma list of literal values | None; any value of the column's type is accepted. |
| `policy-row-scope` | table | `column = {context-key}` | None; rows are not filtered by a row-scope predicate. |
| `policy-row-scope-roles` | table | Comma list of grants | Applies `policy-row-scope` to every non-admin caller. |
| `policy-row-scope-exempt` | table | Comma list of grants | None; no non-admin grant bypasses `policy-row-scope`. |
| `policy-write-scope` | table | `\|`-joined terms: `column = {key}` or `column in schema.table(member_col: filter_col = {key}[, flag_col])` | None; writes are not scoped by row. |
| `policy-write-scope-exempt` | table | Comma list of grants | None; no non-admin grant bypasses `policy-write-scope`. |
| `policy-write-when` | table | `and`-joined terms: `column = literal`, `column <> literal`, `column is null`, `column is not null` | None; a stored row's own values never refuse an update or delete |
| `policy-write-when-code` | table | Error code (letters, digits, `_`) | Required with `policy-write-when` |
| `policy-write-when-actions` | table | `update`, `delete` or both | Both |
| `fk-requires` | column | `and`-joined terms over the parent table, as for `policy-write-when` | None; any parent row may be referenced |
| `fk-requires-code` | column | Error code (letters, digits, `_`) | Required with `fk-requires` |
| `policy-self-deny` | table | Comma list of column names | None; callers may update listed columns on their own row if otherwise allowed. |
| `policy-self-column` | table | Single column name | `user_id` (used only when `policy-self-deny` is set on the table). |

A grant bracket lists the grants that unlock that action; a caller holding ANY listed
grant passes. A bracketless token is unconditional: it admits every caller, including one
who hasn't signed in when the endpoint has no login gate (`DisableAuth: true`):

```text
main.projects { policy-actions: read, create, update[projects.manage], delete[projects.manage,invoices.manage] }
```

`policy-actions` is an allow-list. Because `main.documents` above declares column denials
with no `policy-actions`, every non-admin read of it is denied.

That holds for any policy key: `main.stock { policy-write-deny: reorder_pt }` on its own
denies every non-admin action and drops the table from their schema (in the desktop UI it
leaves the table list). The model load logs a warning for each such table, naming the keys
and the fix, but enforces the rule as written. To protect a column and keep the table, list
the actions too: `main.stock { policy-actions: read,create,update,delete; policy-write-deny: reorder_pt }`.

An unknown token or a malformed bracket fails model load with the valid action names in
the message. Dropping a typo silently would leave an empty allow-list, which reads as
"no policy" and grants everything.

**The allow-list is a product surface.** The admin bypass covers the *grant*
requirement only — a bracketed action, a `-roles` list, a row scope. It does not cover
an absent action: when a policy lists any actions at all, an action it omits is refused
to admins too, with the same generic denial. If admins should delete from
`main.projects` above, declare the action: `delete[projects.manage,invoices.manage]` —
the admin bypass then covers the bracket; do not rely on it for an unlisted action. The one carve-out is an empty-actions policy
(column denies only, or `policy-default: deny` with no further metadata): there the
historical admin bypass is unchanged, so the internal admin probes keep working. A
`link-read` object never takes it: with no actions of its own listed it is refused to every
signed-in caller, admins included (see [Link reads](/BifrostQL/guides/link-reads/)).

## Scope rows to the caller

`policy-row-scope` takes exactly one term: a column, `=`, and a context key in braces.

```text
main.members { policy-actions: read,create,update,delete }
main.members { policy-row-scope: user_id = {user_id} }
main.members { policy-row-scope-roles: member }
main.households { policy-row-scope: household_id = {household_id} }
```

For example, time entries can be self-scoped while allowing holders of
`time.edit_others` to edit colleagues' entries. Separate properties in a rule block with
`;`, not `,`, and include `policy-actions` so ordinary callers can read and update their
own rows:

```text
main.time_entries { policy-actions: read,update; policy-row-scope: user_id = {user_id}; policy-row-scope-exempt: time.edit_others }
```

The exemption wins over `policy-row-scope-roles`, applies to reads, updates, and
deletes, and is skipped for inserts. It removes only the row predicate; tenant
filtering remains.

The compiler turns that into a filter the pipeline ANDs alongside the tenant filter, so
the predicate is parameterized and composes with every other transformer. Equality is the
only operator. There are no functions, no `AND`, and no `OR`, so a row scope can be
checked by reading it.

Both failure modes are fail-closed and answer with a generic message:

- A malformed expression is a misconfiguration and refuses the query.
- A missing context value refuses the query. A caller with no `user_id` sees no rows
  rather than every row.

Row scope applies to reads, updates, and deletes. An insert has no existing row to scope,
so the scope is skipped there — constrain inserts with `policy-actions` instead.

## Scope writes through a membership table

`policy-write-scope` decides which rows a caller may insert, update and delete. Reads are
untouched: pair it with `policy-row-scope` or `auto-filter` if reads need narrowing too.
Write a term per way into scope and join them with `|`; a row is in scope when any term
holds:

```text
public.time_entries { policy-write-scope: person_id = {person_id} | person_id in public.person_managers(person_id: manager_id = {person_id}) | project_id in public.project_people(project_id: person_id = {person_id}, manages); policy-write-scope-exempt: time.edit_others }
public.project_tasks { policy-write-scope: project_id in public.project_people(project_id: person_id = {person_id}, manages); policy-write-scope-exempt: projects.edit_all }
public.people { policy-write-scope: id = {person_id}; policy-write-scope-exempt: people.manage }
```

There are two term forms:

- `column = {key}`: the row's column equals the user-context key's value. When the key
  holds an array, the column must be one of its values.
- `column in schema.table(member_col: filter_col = {key}[, flag_col])`: the row's column
  is one of the `member_col` values of the membership table's rows whose `filter_col`
  equals the key (or one of its values). When you name a boolean `flag_col`, only rows
  where it is true count. `project_id in public.project_people(project_id: person_id = {person_id}, manages)`
  reads "the row's `project_id` is a project the caller manages".

The keys come from the caller's user context. A [`user-context-function`](/BifrostQL/guides/authentication/)
can load them, `person_id` and array keys included.

What is checked:

| Write | Checked against |
|---|---|
| Insert | The row as the database stored it, read back by its key after the INSERT, in the same transaction. A column the database fills (a default, an identity, a trigger) and a membership row an `AFTER INSERT` trigger writes both count. |
| Update | The stored row, so you may only touch rows in scope, and the row as the update leaves it, so you may not move a row out of scope. |
| Delete | The stored row. |

So a project manager can create a project whose key is a database default when a trigger
makes the creator its manager:

```text
public.projects { policy-write-scope: id in public.project_people(project_id: person_id = {person_id}, manages) }
```

The insert writes the project, the trigger inserts the `project_people` row, and the check
then finds the new project's `id` among the projects the caller manages. When the inserted
table is itself the membership table, the new row counts toward its own scope.

To read the inserted row back, the engine needs its key. A single-column key is known when
it is an identity column, when the insert wrote it, or on PostgreSQL, which returns the key
column itself. A composite key must be written in full. An insert whose key cannot be
known, for example a SQL Server `uniqueidentifier` key filled by `NEWID()`, is refused with
`ACCESS_DENIED`, the same as a row out of scope.

The check is SQL that runs inside the write's transaction. Membership rows written
earlier in the same `_batch`, `save` or server operation therefore count. A batch can
add the caller as a project's manager and then add the project's tasks. On a write-scoped
table, each row of a batch or save level is checked and written in turn, so the rows
before it are visible. On PostgreSQL, adjacent inserts in a `_batch` are written together
when all of them are in scope both before and after the run, and in turn otherwise; see
[With a write scope](/BifrostQL/reference/bulk-batch-performance/#with-a-write-scope).
Updates and deletes in a large `_batch` share statements there too, under the same rule; see
[Updates and deletes with a write scope](/BifrostQL/reference/bulk-batch-performance/#updates-and-deletes-with-a-write-scope).
On other databases a `_batch` on the table never takes the set-based bulk path.

A write outside the scope is refused with `ACCESS_DENIED` and the message `The write is
outside the caller's write scope.`, and the whole write rolls back, the rest of its
batch or save included. A refused insert takes the rows its triggers wrote with it, and
no mutation observer, CDC event or history row records it. An update or delete whose key
matches no row is still the zero-row no-op it is on any table. That includes a row
another tenant owns, so a refusal never reveals that a row exists. A stale
`concurrency-token` on a row in scope still answers `CONFLICT`.

### Say whose rows the caller may write

The refusal's sentence names no table, so on its own it does not tell a person what to do. Give
the table a `write-scope-message`, and a write refused only because its row is outside the
caller's `policy-write-scope` or `auto-filter` answers that sentence instead, with the same
`ACCESS_DENIED` and nothing written:

```text
public.time_entries { write-scope-message: `You can't change this time. You can change your own time, the time of people you manage and time on projects you manage; ask an Administrator for anyone else's.` }
```

Wrap a sentence that holds a `;` in backticks, as above. One sentence serves both scopes and every
term of them, so word it to be true for each: name every route into scope together. It answers on
every path the two refusals cover: single writes, `_batch`, `save` and `sync`, server operations
and the protocol adapters, except gRPC, which forwards only its own fixed refusal texts and answers a sentenced refusal with its generic denial. A table without the key,
and every other refusal (a policy action, a column grant, `policy-self-deny`, a key missing from
the caller's context), keep their own sentence. Which writes are refused does not change:
`policy-write-scope-exempt`, the admin role and `auto-filter-bypass-role` still lift the scope.
Model load refuses an empty sentence and one on a table with neither scope. A
[profile](/BifrostQL/guides/profiles/) may word it its own way.

Select [`_can { update delete }`](#what-the-caller-sees) on a write-scoped table to learn,
per row, whether an update or delete would pass the scope before trying it.
For a row that does not exist yet, ask [`_canCreate`](#ask-before-a-create): it judges an
insert of the values you name against the same scope.

The scope covers every write path: generated insert, update, upsert and delete, `_batch`,
`delta`, `save` and `sync`, server operations, and the protocol adapters' writes through
`IMutationIntentExecutor` (pgwire, OData, gRPC and the rest). A filtered set-update
(`updateWhere`) is refused on a write-scoped table because it has no key to answer for.
Use `_batch` instead.

Exemptions and failures:

- The model admin role (`policy-admin-role`) and any grant listed in
  `policy-write-scope-exempt` bypass the scope. Grants are the caller's roles and
  permissions, the same ones `policy-actions` brackets check.
- A key missing from the user context, or null, refuses the write with `ACCESS_DENIED`.
- An empty array key matches nothing, so a manager of nobody writes only through the
  other terms.
- A malformed term, a membership table the model does not have, an unknown column, or a
  flag column that is not boolean fails model load and names the problem. Name the
  membership table as `schema.table`. A bare name works only when it is unique across
  schemas.

Every value is a bound parameter. Every table and column name is resolved against the
model and quoted by the dialect, never copied from the metadata text. MySQL cannot
update or delete a table that its own WHERE subquery reads, so on MySQL a membership
term should not name the scoped table itself.

## The admin role

No role bypasses policy unless the model names one:

```text
:root { policy-admin-role: ops }
```

A caller holding the named role bypasses policy *grants* — never an absent allow-list entry
(see [Declare a policy](#declare-a-policy)). Without the key, a claim spelled `admin`
is an ordinary grant: identity providers issue that word for their own administrators, and
it opens nothing your metadata does not grant it.

The load stamps the root value onto every table, so each seam that reads a table's policy
(reads, writes, `_dbSchema`, `_can`, state-machine role checks, the MCP, LDAP, gRPC, S3 and
pgwire catalogues) and the two that read the model's (server operations, encrypted-column
unmasking) all answer from the one declaration. The key is model-wide: a table that declares
a different `policy-admin-role` fails model load.

The engine's own bookkeeping writes (the state-transition audit row and a declarative
workflow's `audit` step) pass policy grants as the engine, through an in-process marker no
request can supply, not through any role. They also pass an action that `policy-actions`
omits, so `audit_log { policy-actions: read }` refuses client inserts and still records them.
In versions after NuGet `0.4.1326`, an audit table no rule names is closed to callers and still
records them too.

:::note[Upgrading]
Through NuGet 0.4.740, `admin` was a hard-coded bypass role at every seam, and constructor
arguments on the policy transformers changed only the two seams that read them. When
upgrading a model that relied on `admin` bypassing policy, add
`:root { policy-admin-role: admin }`.
:::

## Rules the admin cannot bypass

`policy-self-deny` prevents a caller from changing listed columns on their own
row, including callers with the administrator role. An update that writes a
listed column on the caller's own row is refused with `ACCESS_DENIED` and the
message `The caller may not change these fields on their own row.`, on a
`concurrency-token` table too. The update also carries "not the caller's own
row" in its `WHERE`, combined with any row scope. A key that matches no row the
caller can see, another tenant's row included, stays the zero-row answer it gets
on any table, so the refusal never confirms a row the caller could not read. A
row whose self column is `NULL`, such as a person who has never signed in,
belongs to nobody and can be edited. `_can.update` answers from the same SQL (see
[What the caller sees](#what-the-caller-sees)). `policy-self-column` names the table column that holds the row
owner's user id (defaulting to a column named `user_id`); BifrostQL compares
that column to the caller's fixed `user_id` user-context key. That context key
is not `user-audit-key`, which identifies the audit claim used for
created-by/updated-by stamps. The admin bypass is not consulted for this rule
because allowing an administrator to change their own permissions would defeat
the self-protection decision. An update that writes the self column itself to the
caller's own user id is refused the same way, so a caller cannot set a denied field
on someone else's (or nobody's) row and then take the row over, or give their own
row away and take it back. Writing the self column to another id, or to `NULL`, is
an ordinary update. A caller with no `user_id` in context is refused
with the same generic message as a missing row-scope value.

Inserts are held to the rule too, so a caller cannot delete their own row and
insert it again with new values. After the INSERT, in the same transaction, the
row is read back by its key. If its self column holds the caller's user id, the
insert is refused with `ACCESS_DENIED` and the same message when it wrote any
listed column, or when a listed column it left out holds a non-NULL value (a
column default). It doesn't matter who filled the self column: the client, a
`populate: created-by` audit column, a default or a trigger. An insert whose key
can't be read back (for example a SQL Server `uniqueidentifier` key filled by
`NEWID()`) is refused the same way, and inserts into the table take one statement
per row. A caller with no `user_id` owns no row, so the insert rule doesn't apply
to them. Deletes are unaffected.

```text
public.users {
  policy-actions: read, update;
  policy-self-deny: permission_profile_id, cost_rate;
  policy-self-column: id;
}
```

List the table's actions alongside the rule: any policy key makes the table
policy-bearing, and a policy with no listed actions denies every non-admin action.

## Close a row to further writes

`policy-write-when` states what a stored row must look like for an update or a delete to
touch it. Use it for rows that close: a protected type, a locked time entry, a billed line.
Available from v0.4.56; v0.4.55 and earlier do not know the key.

```text
public.invoice_item_types {
  policy-write-when: is_protected = false;
  policy-write-when-code: protected_item_type;
  policy-write-when-actions: update, delete;
}
public.time_entries { policy-write-when: locked_at is null and status <> 'billed'; policy-write-when-code: entry_locked }
```

Terms are joined by `and`. Each is `column = literal`, `column <> literal`, `column is null` or
`column is not null`; a literal is a number, `true`, `false` or text in single quotes (`''` is
one quote). A comparison with a `NULL` column is not true, so the row is refused.
`policy-write-when-actions` defaults to both actions, and a soft delete is a delete.

A write to a row that fails the condition is refused, and nothing is written:

```json
{ "errors": [{ "message": "This record can no longer be changed this way.", "extensions": { "code": "protected_item_type" } }] }
```

- The rule holds on single-row writes, upserts that find the row, `_batch`, `save` and `sync`,
  server operations and the protocol adapters. One refused row rolls the whole batch or save back.
- The row is read under the update lock in the write's own transaction. A write that waited for a
  concurrent change is judged on what that change left.
- The stored row is judged, not the row the write would leave. An update may set the column that
  closes the row, and cannot reopen a closed one.
- It is a rule about the row, so the admin role does not bypass it. Reopen a row in SQL, or through
  a [server operation](/BifrostQL/guides/server-operations/) that runs its own statement.
- A row the caller cannot reach (another tenant's, one outside a row or write scope) answers as it
  would without the rule, so the code never confirms that such a row exists.
- A delete must name the full primary key. One by other columns is refused with
  `PARTIAL_PRIMARY_KEY`, since it would leave the closed rows behind.
- Undoing a deferred change set reports a row that has closed since as a conflict with your code,
  and goes on with the rest.
- Reads and inserts are unaffected. `_can { update delete }` is `false` for the actions the rule
  refuses.
- `updateWhere` is refused on the table, because it would skip closed rows without saying so.
- Unlike other `policy-*` keys, this one does not make the table policy-governed: with no
  `policy-actions`, everyone who could write the table still can.
- Rows the database itself removes through `ON DELETE CASCADE` are not judged.

GraphQL clients get the declared code. gRPC, OData, pgwire and the other front doors refuse the
write with their own generic failure.

## Require a live parent row

`fk-requires` on a foreign key's column states what the referenced row must look like before a
write may point at it, such as "time goes only on a live task". Available from v0.4.56;
v0.4.55 and earlier do not know the key.

```text
public.project_tasks.task_id { fk-requires: archived = false; fk-requires-code: task_not_live }
```

The terms are those of [`policy-write-when`](#close-a-row-to-further-writes), over the parent
table's columns. If the parent table has `soft-delete`, a deleted parent is refused as well, with
no term for it.

A refused write answers the declared code, and a `_batch`, `save` or `sync` rolls back whole:

```json
{ "errors": [{ "message": "A referenced row can no longer be used.", "extensions": { "code": "task_not_live" } }] }
```

- It is judged on every insert that makes the reference and on an update that names the foreign
  key, even with the stored value. An update that does not name it may keep a parent that has since
  closed, so old rows stay editable. A foreign key column that is part of the table's own primary
  key only finds the row, so an update may always name it. A delete is never judged. A nested `save` child names the key it is nested under.
- The parent is read in the write's own transaction, under a lock that makes a concurrent change to
  it wait (or the write wait for the change and judge what it left). On PostgreSQL and MySQL other
  writes that reference the same parent are not blocked. On SQL Server they wait for each other
  until the first commits, so keep a batch that references a busy parent short; two batches that
  reference the same parents in opposite orders can deadlock, and the loser answers `SAVE_CONFLICT`.
- Another tenant's parent and a missing one keep the tenant check's answer, `ACCESS_DENIED` with
  "A referenced row is not available.", so the code never confirms that such a row exists. Where
  the parent table has no `tenant-filter`, a missing parent fails the condition.
- A `NULL` foreign key references nothing and passes. The admin role does not bypass the rule.
- **Known limit:** on PostgreSQL, inserts into one table at the same level of a nested `save` are all
  judged before the first of them is written. If a trigger on an earlier row closes the parent, or
  moves it to another tenant, the later rows of that level are still written. A `_batch` judges each
  such row after the rows before it.
- Model load refuses the key on a column that is not in exactly one database foreign key, a
  condition the parent table cannot answer, and a missing code.

## Deny columns

Column gating has two directions and two flavours. A denied column is enforced
in one of two **deny modes** (see [Mask or refuse](#mask-or-refuse)): `refuse`
rejects the request, `null` masks the value to null in the selection. Under
either mode a denied column is **always refused as a filter, sort, or
aggregate input** — masking is for selection only, and an ORDER BY over a
masked column is still a value oracle. Both deny lists are qualified by a
`-roles` key that narrows the denial to the grants listed; omitting it denies
every non-admin caller.

| Direction | Deny | Qualifier | Grant gate |
|---|---|---|---|
| Read | `policy-read-deny` | `policy-read-deny-roles` | `read-requires` (column selector) |
| Write | `policy-write-deny` | `policy-write-deny-roles` | `write-requires` (column selector) |

## Mask or refuse

The read side picks its enforcement per column with `deny-mode: null | refuse`,
set on the column selector or on the table (the column value wins):

- `null` (mask) — the caller selects the column and gets `null` for it; the
  rest of the row is unaffected. One query serves every caller with per-caller
  nulls, whether the column is selected by its database or GraphQL name.
- `refuse` — the query is rejected with a generic `ACCESS_DENIED` error that
  never names the column or table.

The default depends on the gate's source: `read-requires` masks by default;
`policy-read-deny` refuses by default, so configurations shipped before
`deny-mode` existed behave as they did. Set `deny-mode: null` on a
read-deny column to convert its throw into a mask.

Setting both `policy-read-deny` and `read-requires` on the same column is
rejected at model load; remove one key. (On the write side, `write-requires`
and `policy-write-deny` may coexist on the same column.)

```text
main.members { policy-actions: read,update }
main.members.cost_rate { read-requires: rates.view_cost }
main.members.hourly_rate { read-requires: rates.view_cost; deny-mode: refuse }
main.secrets { policy-actions: read; policy-read-deny: token; deny-mode: null }
```

A member selecting `cost_rate` receives `200` with `cost_rate: null`; a holder
of `rates.view_cost` receives the value. The same member filtering, sorting, or
aggregating on `cost_rate` (`_agg`, grouped `<table>Aggregate`) is refused —
and so is selecting `hourly_rate`, which opted back into `refuse`. The mask
rides the shared read seams, so the GraphQL door and every protocol adapter
(pgwire, OData, gRPC, MCP) return the same per-caller nulls for both key forms
— `read-requires` and `policy-read-deny` with `deny-mode: null` — and refuse
the same filter, sort, and `_agg` references. Mask-able columns
are emitted nullable in the GraphQL type even when the database column is
`NOT NULL`; otherwise the mask would surface as a non-null execution error.

`write-requires` is the write side's grant dimension: a column-selector rule
naming the grants, any one of which the caller must hold to write the column.
The gate is **presence-keyed** — sending the column at all is a write, even
sending the value already stored; an update that does not touch the column is
unaffected. It never applies to a delete (a delete carries no writable columns;
`policy-actions` is the delete tool). Include `policy-actions` on each table so
callers can reach the table before column rules are evaluated:

```text
main.dues_invoices { policy-actions: read; policy-read-deny: amount_cents; policy-read-deny-roles: officer,event_manager,member,read_only }
main.users { policy-actions: read,update }
main.users.cost_rate { write-requires: team.manage }
```

Here a caller with the `finance` role reads `dues_invoices` including
`amount_cents`, while a `member` caller can read other columns of
`dues_invoices` but is refused when selecting `amount_cents`. On `users`,
`cost_rate` is readable by any caller and writable only by a `team.manage`
holder. When both `write-requires` and `policy-write-deny` name the same
column, precedence is requires first, then deny: holding the grant lets the
caller past `write-requires`, but a matching `policy-write-deny` entry still
refuses the write.

A refused column write answers `ACCESS_DENIED` with a generic sentence, `The
mutation writes a field that is not permitted by authorization policy.`, which
names neither the cause nor a next step. `write-requires-message` gives a
column the sentence its refusal should say instead:

```text
public.people.profile_id { write-requires: people.permissions; write-requires-message: You can't assign profiles. Leave the profile out (a new person is a Member), or ask an Administrator to set it. }
```

The sentence answers a write refused only because the caller holds none of the
column's `write-requires` grants, with the same `ACCESS_DENIED`, on every path
that refusal covers: `insert`, `update`, `upsert`, `<table>_batch`, `save` and
an operation-id replay. A write also refused for another column without that
same sentence, for the column's `policy-write-deny` entry, or for a value
outside its `writable-values` keeps the generic sentence, so the sentence is
never offered where following it would not be enough. Which writes are refused
does not change. The key is wording, not a rule: a [profile](/BifrostQL/guides/profiles/)
may set or change it. Model load refuses it on a column without
`write-requires`.

On the write side, schema generation shapes input types by whether the denial is
unconditional or grant-conditional:

- A column write-denied for **every** caller (unconditional `policy-write-deny`,
  no roles) leaves the table's insert/update input types entirely, so a NOT NULL
  server-maintained column does not make the table un-insertable. It leaves the
  `save`, `sync` and `updateWhere` inputs too. A write that names it anyway (in
  `insert`, `update`, `upsert`, `<table>_batch`, `delta`, `save`, `sync` or
  `updateWhere`, inline or in a variable) fails validation with
  `Column 'reorder_pt' on 'stock' is read-only.`, `extensions.code`
  `COLUMN_READ_ONLY` and `extensions.columns` `["reorder_pt"]`. That holds only
  for a column the caller may read: a column hidden from the caller by
  `policy-read-deny`, a `visibility: hidden` column, or a column of a table the
  caller cannot read answers exactly like a name that does not exist (GraphQL's
  unknown-field error), so the message never confirms a hidden column.
- A grant-conditional column (a role-qualified deny, or `write-requires`) stays
  in the shared input type but becomes optional there, so a caller without the
  grant can omit it. The mutation pipeline remains the enforcement backstop.

### Constrain values

Use a column selector to allow only a comma-separated list of literal values:

```text
public.permission_profiles.is_builtin { writable-values: false }
```

Values are compared after scalar coercion to the column type; strings are
case-insensitive. This is an exact allow-list only: it supports no operators,
ranges, or presence requirement. The rule applies when the column is present in
insert or update data, is bypassed by admins, and does not require a grant.
Each literal is coerced to the column type at model load; a literal that
cannot be coerced (`false` on an integer column) fails load naming the key,
the column and the literal.

## Worked example: application guards as metadata

A membership-manager application typically hand-writes its authorization checks
in endpoint code. The HostedSpa sample (`samples/HostedSpa/appsettings.json`)
expresses each one as a metadata line:

| Rule | Metadata line |
|---|---|
| Closed application baseline | `policy-default: deny` on `:root` |
| Rows of the login's own club only | `main.app_users, main.audit_log, main.members, main.member_memberships, main.membership_plans, main.dues_invoices, main.dues_payments, main.events, main.event_attendance { tenant-filter: tenant_id }` |
| Operational tables for every signed-in caller | `main.members, main.member_memberships, main.membership_plans, main.event_attendance { policy-actions: read[signed-in],create[signed-in],update[signed-in],delete[signed-in] }` |
| Finance-only deletion of invoices and payments | `main.dues_invoices, main.dues_payments { policy-actions: read[signed-in],create[signed-in],update[signed-in],delete[dues.manage] }` |
| Officer-only content deletion | `main.events { policy-actions: read[signed-in],create[signed-in],update[signed-in],delete[events.manage] }` |
| Finance-only money writes | `main.dues_payments.amount_cents { write-requires: dues.manage }` |
| Masked salary-like reads | `main.app_users.roles { read-requires: members.manage; deny-mode: null }` |
| Own-member rows, with officer exemption | `main.members { policy-row-scope: user_id = {user_id}; policy-row-scope-exempt: members.manage }` |
| Constrained status and self-protected role | `main.dues_invoices.status { writable-values: open,paid,void }` and `main.app_users { policy-actions: read[signed-in],update[members.manage]; policy-self-deny: roles }` |

`app_users` is also the table the sample signs users in from, so it is served only because
`main.app_users { visibility: visible }` names it (see
[Authentication](/BifrostQL/guides/authentication/)).

The permissions those lines name come from the grant resolver: `Program.cs`
registers `AddBifrostGrantResolver` with a role-to-permission catalogue (`officer`
resolves to `members.manage` and `events.manage`, `finance` to `dues.manage`, and
`admin` — the role the sample's `:root { policy-admin-role: admin }` names — to every
permission the catalogue names), the
place a production app queries its `role_permissions` table instead. Grants are the
union of the login's roles and those permissions, and `_grants` reports that set.
The admin mapping changes nothing the evaluator decides; it keeps `_grants` honest
for a client that shapes its controls from the discovery query.

The resolver also gives every login the grant `signed-in`, whatever its role. It runs only
for an authenticated caller, so `read[signed-in]` asks for a sign-in. Only
`main.widgets { policy-actions: read }` has no bracket, and anyone can read that table.

Clients discover these decisions through `_dbSchema`, `_grants`, `_can` and `_canCreate`
(see [Ask first](#ask-first)); they do not recreate the guards in UI or endpoint
code. The sample's sidecar workflow endpoints ask the request's `IPolicyGate`
(awaited from `IPolicyGateAccessor`) before their first write, so REST and GraphQL
share one evaluator.

## What the caller sees

A denial names no table, column, or action:

- A denied table read or write answers `Access denied by authorization policy.`
- A read referencing a refused column answers `The query references a field that is not permitted by authorization policy.`
- A mutation writing a denied column or a disallowed `writable-values` literal answers `The mutation writes a field that is not permitted by authorization policy.`

All three messages carry `extensions.code: "ACCESS_DENIED"` and map to the same wire
status on every protocol adapter, so a caller cannot tell a denial from a miss by
watching status codes.

A denied read returns a standard GraphQL error envelope:

```json
{
  "data": { "events": null },
  "errors": [
    {
      "message": "Access denied by authorization policy.",
      "extensions": { "code": "ACCESS_DENIED" }
    }
  ]
}
```

A masked column succeeds and returns `null` for callers without the required grant. With
`main.members.cost_rate { read-requires: rates.view_cost }`, a member running:

```graphql
query {
  members(limit: 1) {
    data {
      id
      cost_rate
    }
  }
}
```

receives:

```json
{
  "data": {
    "members": {
      "data": [
        { "id": 1, "cost_rate": null }
      ]
    }
  }
}
```

Tables with `policy-row-scope` also expose the per-row computed field
`_can { update delete }`. It reports the caller's effective capability after
both the row-scope match (or exemption/admin bypass) and `policy-actions` are
applied; selecting `_can` automatically projects its scope column. Tables with
`policy-self-deny` expose it too, with or without a row scope. On the caller's own
row (self column equal to the caller's user id) `update` answers `false`, admins
included, when the listed columns and the self column are every column the caller
could otherwise write there: then no update of that row can succeed. When another
column is writable (a person's own `first_name` beside a listed `profile_id`),
`update` follows the other rules, because an update that writes no listed column
succeeds; the write still refuses the listed columns, so a form that follows `_can`
keeps those fields read-only on the caller's own row by its own configuration.
"Could otherwise write" counts the columns an update can set (not the key, not an
identity or computed column, not hidden, not an audit stamp or the tenant column the
server fills) that the caller's column policy lets them write
(`policy-write-deny`, `write-requires`). A listed key column refuses every update of
the caller's own row, since every update sends the key, so `update` is `false` there.
`delete` is unaffected. A row whose self
column is `NULL` is no one's own row, so `update` follows the other rules there, as
the write does. A row read without the caller's user id answers `false`. Tables with `policy-write-scope` expose it
too: `update` and `delete` are `false` on a row outside the caller's write scope, judged
on the stored row exactly as an update or delete of it would be, with the same admin and
`policy-write-scope-exempt` bypass. The write scope is evaluated in the read's own SQL,
one expression per row and no extra query. A key missing from the caller's context, or an
empty array that matches nothing, answers `false` rather than failing the read. Tables with
`policy-write-when` expose it as well: `update` and `delete` are `false` on a stored row the
rule closes to that action, for admins too. Tables with
both row scope and `history` are rejected at model load, so `_can` never shares
an audit trail.

```graphql
query {
  members(limit: 2) {
    data {
      id
      _can {
        update
        delete
      }
    }
  }
}
```

```json
{
  "data": {
    "members": {
      "data": [
        { "id": 1, "_can": { "update": true, "delete": true } }
      ]
    }
  }
}
```

### Ask first

A client should not discover authorization by trying and failing. Three root fields let it
ask up front, and [`_canCreate`](#ask-before-a-create) asks about one proposed row: `_dbSchema` answers per caller — each table carries `allowedActions`
(`read, create, update, delete`, resolved through the policy evaluator, without any write
the server's database login holds no grant for) and each column
carries `readable`/`writable`; `_grants` returns the caller's own grant set (the union of
its roles and permissions); and `_policyGrants` returns the sorted catalogue of every
grant name the model's policy metadata references, which is what a profile editor lists
when assigning capabilities. The compatibility field `isEditable` only means "the table
has a key" — it is not an authorization answer. See
[`_dbSchema` introspection](/BifrostQL/reference/db-schema/).

```graphql
query {
  _grants
  _policyGrants
  _dbSchema(graphQlName: "app_users") {
    graphQlName
    allowedActions
    columns {
      graphQlName
      readable
      writable
    }
  }
}
```

### Ask before a create

`allowedActions` says whether the caller may create rows in a table at all. It cannot say
whether a particular row would pass, because a write scope, a tenant pin or an auto-filter
judges the row's values. `_canCreate` answers that before the row exists:

```graphql
query CanSubmit($values: JSON) {
  _canCreate(table: "week_submissions", values: $values)
}
```

```json
{ "values": { "person_id": "6f1c2b9e-1d4a-4c55-9a1e-0c7d2f3b8a61", "week_start": "2026-12-07" } }
```

```json
{ "data": { "_canCreate": false } }
```

`table` is the table's GraphQL name (schema-qualified when the bare name is ambiguous) and
`values` is a JSON object of the proposed columns by GraphQL field name. Pass it as a variable,
as above; written inline it is a string of JSON text (`values: "{\"person_id\": 1}"`), because
the `JSON` scalar takes no object literal. The answer is `true` only when an
insert of those values would pass:

- the table's `create` action (`policy-actions`) and the database login's own grants;
- the column write rules (`policy-write-deny`, `write-requires`, `writable-values`) for
  the columns named;
- the tenant pin and the `auto-filter` claims, applied to the values as the insert applies
  them (a tenant column is stamped with the caller's tenant whatever the values say);
- the write scope, with its admin and `policy-write-scope-exempt` bypass.

Each rule runs through the code the insert itself runs, on the same values, so the answer
and the write cannot drift apart. The write scope is rendered by the builder the insert uses
and run as one `SELECT` that reads the membership tables. A column the values leave out
is `NULL`, so it matches no write-scope term: name every column the scope reads. A key
missing from the caller's context, or an empty array key, answers `false` rather than an
error, as the insert fails closed.

Asking writes nothing and runs no constraint, trigger, default, validation rule,
state-machine check, self-deny check or tenant foreign-key check. Those still refuse, or
fill, at the write. A database default or trigger that would put the row in scope (an
`AFTER INSERT` trigger that adds a membership row, say) is not seen, so such a row answers
`false` here and is still admitted by the insert. An unknown table, or a field the table does
not have, is an error that names neither.

A screen that offers **Submit** on a week with no submission row asks `_canCreate` with the
week's person, and offers the button only on `true`.

A grant your SQL checks (a row-level security policy, a view, a function) or your server code
checks is not in any policy key, so the catalogue cannot find it. List it at the root so a profile
editor still offers it:

```
:root { policy-extra-grants: reports.export, billing.refund }
```

The names join `_policyGrants`, de-duplicated and sorted with the rest. The key grants nothing
and gates nothing. The list is split like every other grant list (comma-separated, trimmed), and
model load refuses one that names no grant.

For a `member` caller against the HostedSpa rules above, `roles` is masked (`read-requires: members.manage; deny-mode: null`), so it remains listed with `readable: false` (the other columns are left out of this sample):

```json
{
  "data": {
    "_grants": ["member", "signed-in"],
    "_policyGrants": ["dues.manage", "events.manage", "members.manage", "signed-in"],
    "_dbSchema": [
      {
        "graphQlName": "app_users",
        "allowedActions": ["read"],
        "columns": [
          { "graphQlName": "user_id", "readable": true, "writable": true },
          { "graphQlName": "email", "readable": true, "writable": true },
          { "graphQlName": "roles", "readable": false, "writable": false }
        ]
      }
    ]
  }
}
```

## The schema surface hides denied tables

The standard GraphQL schema (`__schema` introspection) is generated from the database
model and cached per profile, so it is shared across callers on that profile. Per-caller
discovery surfaces — `_dbSchema`, the MCP schema tools, the pgwire catalog, gRPC
reflection, the OData `$metadata` document, and the app-metadata overlay — project the
model through `SchemaReadVisibility` using the same policy evaluator before describing
anything.

In those per-caller projections:

- A table the caller may not read is absent (and in `_dbSchema`, a readable table with no
  visible columns is also absent).
- A refused column (`policy-read-deny` with default `deny-mode: refuse`, or
  `read-requires` with `deny-mode: refuse`) is omitted from its table.
- A masked column (`read-requires` with default `deny-mode: null`, or `policy-read-deny`
  with `deny-mode: null`) stays listed so callers can select it; `_dbSchema` marks it
  `readable: false`.
- A foreign-key edge is published only when both end tables and all key columns are
  visible.

A policy that fails to evaluate hides the table, including from admins. Because parsing
throws before the admin bypass runs, a broken policy costs visibility rather than leaking
data.

Denied and nonexistent tables look identical. A lookup returns nothing in both cases, so
the per-caller schema surface is not an existence oracle.

Visibility governs description, not enforcement. Hiding a table from a catalog does not
authorize the data path; protocol adapters still route every data request through the
transformer pipeline for the authoritative answer.

Because every adapter delegates to the same evaluator, `_dbSchema`, the MCP schema tools,
the pgwire catalog, gRPC reflection, the OData `$metadata` document, and the app-metadata
overlay agree on what a caller can see (see
[Protocol Adapters](/BifrostQL/concepts/protocol-adapters/)).

## Gate a state transition by role

A state machine's transitions can require a grant (a role or a permission), checked through the same evaluator.
Separate transitions with `|` because `;` separates metadata properties inside `{ ... }`:

```text
main.orders { state-column: status }
main.orders { initial-state: draft }
main.orders { states: draft,submitted,approved }
main.orders { transitions: draft->submitted|submitted->approved[manager] }
```

A transition with no bracket is open to any caller who passes the table's policy. The
bracketed grant on `submitted->approved` restricts that edge to callers holding `manager`, as a
role or as a permission your grant resolver adds, and to admins. (Permissions count here from
v0.4.56; v0.4.55 and earlier read the roles alone.)
See [Metadata-Defined State Machines](/BifrostQL/guides/state-machines/) for the full
transition syntax.

## Where enforcement happens, and your own endpoints

Two transformers carry the policy, both in the security band ahead of every
application-level module. All filter transformers are ANDed together:

| Pipeline | Order (priority) |
|---|---|
| Reads | `tenant-filter` (0) → `policy` (1) and `auto-filter` (1) → `soft-delete` (100) |
| Writes | `policy` (0) → `tenant-filter` (1) and `auto-filter` (1) → `soft-delete` (100) |

On reads, the policy transformer runs at priority 1, after the tenant filter at priority 0.
On writes, it runs first, at priority 0, before the tenant pin at priority 1, so its column
checks judge the columns the client wrote, never the tenant value the server stamps. A
table with `tenant-filter: tenant_id` and `policy-write-deny: tenant_id` stays writable; a
client that sends `tenant_id` itself is refused.

- The **read** transformer refuses a denied table, injects the row-scope filter, and
  asserts every requested column is readable.
- The **write** transformer maps the mutation to its action (`insert` to create, and so
  on), refuses a denied action or a write-denied column, and attaches the row-scope filter
  to updates and deletes.
- The **write-scope** check (`policy-write-scope`) runs after the whole write chain, in
  the write's transaction, so no host transformer list can leave it out. An update or
  delete is checked before its statement, an insert right after it, on the stored row.

Neither can be skipped. A protocol adapter reaches data through `IQueryIntentExecutor` or
`IMutationIntentExecutor`, and both run the full transformer chain, so no front door has an
API that bypasses policy.

Application endpoints can ask the same evaluator through `IPolicyGateAccessor`:

```csharp
app.MapPost("/payments", async (IPolicyGateAccessor policyGates, HttpContext http) =>
{
    var policy = await policyGates.GetAsync(http.RequestAborted);
    policy.Require("public.payments", PolicyAction.Create);
    return Results.Ok();
});
```

`IPolicyGate` checks table and column policy only; row-level answers come from the data
path or `_can`. Its members are:

| Method | Return / behavior |
|---|---|
| `CanAct(string qualifiedTable, PolicyAction action)` | Returns `PolicyDecision` (`Allowed`, `Reason`) for `Read`, `Create`, `Update`, or `Delete`. |
| `CanReadColumn(string qualifiedTable, string column)` | Returns `PolicyDecision.Allow` only when the column's read disposition is `Allow`; masked or refused columns return `PolicyDecision.Deny`. |
| `CanWriteColumn(string qualifiedTable, string column)` | Returns `PolicyDecision` for writing the column (accepts DB or GraphQL column name). |
| `Require(string qualifiedTable, PolicyAction action)` | Throws `BifrostExecutionError` with message `Access denied by authorization policy.` and `ErrorCode = "ACCESS_DENIED"` when `CanAct` denies. |

`IPolicyGateAccessor` is registered scoped (`IPolicyGate` itself is not registered in DI,
so resolving a gate never blocks on async work):

- **Lazy per-request build:** `GetAsync` projects the caller (awaiting your grant
  resolver) and loads the endpoint's database model on its first call, then reuses the
  gate for the rest of the request. Health checks and static routes that never await the
  accessor trigger no schema load.
- **Unauthenticated or unprojectable callers:** a caller with no projectable identity
  (or an empty supplied user context) receives `PolicyGate.Refused`, which denies every
  check without loading the database model.
- **When `GetAsync` throws `InvalidOperationException`:** when there is no active HTTP
  request; when more than one GraphQL endpoint is registered and the request path matches
  none of them; or when the accessor was resolved from the root service provider (for
  example, captured by a singleton, which would share one caller's gate across requests).

An endpoint that also runs writes under the caller's context should build the gate from that
same context, so the pre-flight and the write answer for one identity and the resolver runs once:

```csharp
var userContext = await http.GetBifrostUserContextAsync();
var policy = await policyGates.GetAsync(userContext, http.RequestAborted);
// ... run the workflow under userContext
```

The gate snapshots the identity's user id, roles, and permissions when `GetAsync` is
called, so mutating the dictionary afterward does not change an existing gate's answers.
Consecutive calls with the same identity reuse the latest build; a call after changing the
identity (such as removing a permission) builds a new gate for the updated contents.

## Verify your policy

Test a policy by running the same discovery and data queries under two different roles
(for example, in GraphiQL or with `curl` against `/graphql` using two session cookies or
bearer tokens):

```bash
curl -sS -X POST http://localhost:5000/graphql \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $MEMBER_TOKEN" \
  -d '{"query":"{ _grants _dbSchema(graphQlName: \"members\") { allowedActions columns { graphQlName readable writable } } }"}'
```

1. Confirm `_grants` lists the roles and permissions you expect for each caller.
2. Confirm `_dbSchema` omits denied tables and refused columns, marks masked columns
   `readable: false`, and lists the expected `allowedActions`.
3. Run a table query and a mutation as each role and confirm that allowed calls return
   rows (with masked columns as `null`) while disallowed calls return `ACCESS_DENIED`.

### Common pitfalls

- **Every read on a table is denied:** adding any policy key (such as `policy-read-deny`,
  `policy-row-scope`, `policy-self-deny`, `read-requires`, or `write-requires`) makes the
  table policy-bearing. Without `policy-actions`, the allow-list is empty and every
  non-admin action is denied. Add `policy-actions: read,...` to the table.
- **A table vanished from `_dbSchema` and adapter catalogs:** when `:root { policy-default: deny }`
  is set, any table without `policy-actions` containing `read` is hidden from non-admin
  callers. A table whose policy fails to parse is also hidden from every caller, including
  admins.

## Related

- [GraphQL API Authentication and OIDC](/BifrostQL/guides/authentication/) — establishing
  the identity policies are evaluated against.
- [Multi-Tenant Organization Data Model](/BifrostQL/guides/org-model/) — tenant isolation,
  the priority-0 filter policy runs behind.
- [One Pipeline, Many Front Doors](/BifrostQL/concepts/protocol-adapters/) — why every
  adapter shares this evaluator.
- [Workflow Mutations and Audit Trail](/BifrostQL/guides/workflow-mutations/) — sidecar
  operations gated by the same engine.
