---
title: "BifrostQL Request Profiles for Multi-View GraphQL APIs"
description: "Serve curated GraphQL schemas from one BifrostQL endpoint using per-request profiles: toggle app modules, enforce role gates, and apply metadata overlays."
---

A profile is a named variant of the API that a request chooses. One host and one database
can serve, for example, a full schema to an internal tool and a narrower, curated schema to a
partner integration. A profile can:

- turn named **application modules** on for the requests that select it;
- require the caller to hold a **role** before it can be selected;
- add its own **metadata rules** on top of the base rules, giving that profile its own
  schema.

A profile cannot switch off tenant isolation, authorization policy, soft delete or audit. See
[What a profile cannot change](#what-a-profile-cannot-change).

## Selecting a profile

A client names the profile on each request:

| Where | Example |
|---|---|
| Header (checked first) | `X-BifrostQL-Profile: curated` |
| Query string | `POST /graphql?profile=curated` |

When both are present the header wins. The value is trimmed. Profile names are matched
case-insensitively. A request that names no profile uses the default profile, described
below.

```bash
curl -sS -X POST https://host/graphql \
  -H 'Content-Type: application/json' \
  -H 'X-BifrostQL-Profile: curated' \
  -d '{"query":"{ __schema { queryType { name } } }"}'
```

A successful request returns HTTP 200 with a standard GraphQL payload:

```json
{"data":{"__schema":{"queryType":{"name":"database"}}}}
```

Request profiles apply to the GraphQL execution pipeline: HTTP GraphQL (`UseBifrostQL`,
`UseBifrostEndpoints`, `UseBifrostGraphQL` / `UseBifrostFrontend`) and the binary WebSocket
transport (`UseBifrostBinary`). On a binary WebSocket connection, the header or query string
is read once from the WebSocket upgrade request and reused for every message on that
connection. Non-GraphQL front doors (pgwire, RESP, LDAP, gRPC, OData, S3, MCP, the LLM chat)
execute through `IQueryIntentExecutor` and `IMutationIntentExecutor` and do not read
`X-BifrostQL-Profile` or `?profile=`. A request on them runs under a profile only when the
server assigns one: your `IBifrostAuthContextFactory` stamps it on the caller, or the mount pins
one (`BifrostChatOptions.Profile` for the [LLM chat](/BifrostQL/guides/llm-chat/#pin-a-profile),
`McpAuthOptions.Profile` for [MCP](/BifrostQL/guides/mcp-server/)). The profile's metadata
overlay then binds every read and write they run. Otherwise they run under the default profile,
like a GraphQL request that names none: the endpoint's base model, security and data-integrity
modules on, and named application modules off. BifrostQL does not
generate a GraphQL subscription type.

## Declaring profiles

In configuration, each child of the profiles section is one profile, keyed by its name:

```json
{
  "BifrostQL": {
    "Profiles": {
      "curated": {
        "label": "Partner API (curated)",
        "requireRole": "partner",
        "modules": [ "my-pricing-module" ],
        "metadata": [
          "dbo.internal_notes { visibility: hidden }",
          "dbo.orders.cost_price { visibility: hidden }"
        ]
      }
    }
  }
}
```

| Setting | `BifrostProfile` property | Type | Default | Meaning |
|---|---|---|---|---|
| `modules` | `Modules` | `string[]?` | `null` | Names of application modules to run for this profile. When omitted (`null`), all registered named application modules run; set `Modules = Array.Empty<string>()` in code to turn all named application modules off. See [Modules](#modules). |
| `requireRole` | `RequireRole` | `string?` | `null` (no gate) | A role the caller must hold. Matched with the principal's role claims (`ClaimsPrincipal.IsInRole`). |
| `label` | `Label` | `string?` | `null` | A display name for host code and tools. BifrostQL does not send it in any response. |
| `metadata` | `Metadata` | `string[]` / `IReadOnlyList<string>?` | `null` (base schema) | Metadata rules applied on top of the base `BifrostQL:Metadata` rules for requests using this profile. |
| `allowWidening` | `AllowWidening` | `bool` | `false` | Lets `metadata` relax a base tenant, soft-delete, visibility or policy rule. Without it such an overlay stops startup. See [What a profile cannot change](#what-a-profile-cannot-change). |

In code, `BifrostProfile.Name` (`string`, default `"default"`) sets the profile name; in
configuration the JSON property name supplies it.

These five settings are the only ones accepted. Any other key, such as a misspelled
`requireRol`, stops the host at startup with an error naming the profile and the key, because
a role gate that silently did not apply would leave the profile open.

`BindStandardConfig` reads `BifrostQL:Profiles`. A host that wires options by hand binds the
section itself, or registers profiles in code:

```csharp
builder.Services.AddBifrostQL(o => o
    .BindStandardConfig(builder.Configuration)          // includes BifrostQL:Profiles
    .AddProfile(new BifrostProfile
    {
        Name = "reporting",
        RequireRole = "analyst",
        Modules = Array.Empty<string>(),
        Metadata = new[] { "dbo.users.password_hash { visibility: hidden }" },
    }));
```

`BindProfiles(section)` and `AddProfile(profile)` are available on both `BifrostSetupOptions`
and `BifrostMultiDbOptions`.

Names beginning with `.` are reserved for BifrostQL's own use: registering one throws an
`ArgumentException` at startup, and requesting one explicitly fails as an unknown profile.
Registering a duplicate name (case-insensitively) overwrites the previous registration
(last-wins). Registration imposes no other character restriction, though unknown-profile
errors echo the requested name only when it is 1–64 characters long and contains only letters,
digits, `.`, `_` or `-`.

## The default profile

A request that names no profile, and every request on a host with no profiles configured,
uses the system default profile (`.default`):

- security and data-integrity modules run as usual;
- named application modules (priority 200 and up) are **off** (`Modules = Array.Empty<string>()`);
- the base metadata rules shape the schema.

Named profiles behave differently when `modules` is omitted: leaving `BifrostProfile.Modules`
as `null` skips application-band filtering and runs **all** registered named application
modules. To turn named application modules off on a custom profile, set
`Modules = Array.Empty<string>()` in code; to enable only specific ones, list their names in
`modules`. An application module that does not implement `IModuleNamed` has no name to list,
so it runs for every request, default profile included.

Registering a profile literally named `default` does not replace the system default for
requests that omit the header and query parameter. It registers a normal profile that
resolves only when a client explicitly requests `X-BifrostQL-Profile: default` or
`?profile=default`.

## Modules

`modules` lists names from `IModuleNamed.ModuleName`. A module is affected by the list only
when both of these are true:

- it implements `IModuleNamed`;
- it is in the application priority band (priority 200 or higher).

Every other module ignores the list and always runs. Query observers are never filtered by
profile. BifrostQL's own built-in modules (tenant filter, policy, soft delete, audit, state
machine, and the rest) all sit below 200, so listing or omitting them changes nothing. The
list is for your own application-band modules; see [Module System](/BifrostQL/guides/modules/)
for writing one and choosing its priority.

`SingleColumnFilterTransformerBase` implements both `IFilterTransformer` and `IModuleNamed`.
A module matching `"my-pricing-module"` from the configuration example above looks like this
and registers with `.AddFilterTransformer<PricingTierFilter>()`:

```csharp
public sealed class PricingTierFilter : SingleColumnFilterTransformerBase
{
    public PricingTierFilter() : base("x-pricing-tier", priority: 200) { }
    public override string ModuleName => "my-pricing-module";
    protected override TableFilter BuildFilter(IDbTable table, string columnName, QueryTransformContext context) =>
        TableFilterFactory.Equals(table, columnName, context.UserContext["pricing_tier"]);
}
```

## Metadata overlays

A profile's `metadata` rules are appended to the base rules, and the model and schema are
built again from the combined set. The database schema is read once and shared across all
profiles; each profile builds its own `IDbModel` and GraphQL `ISchema` in memory on the first
request that selects it and caches the pair by profile name. Cached schemas stay in memory
for the lifetime of the host, so keep the set of registered profiles bounded. A
[schema reload](/BifrostQL/concepts/schema-generation/#reloading-the-schema) replaces the cache:
every profile that had been built is built again against the new schema before the swap, and
the rest stay lazy. `BifrostSetupOptions.ResetSchema` drops the cache outright. Anything metadata can express works
in an overlay, for example:

- hiding a table or column (`visibility: hidden`);
- narrowing the mutation forms on offer (`mutation-forms`);
- tightening a table's policy or row limits.

An overlay may tighten tenant, soft-delete, visibility and policy rules but not relax them,
unless the profile sets `allowWidening`. See [What a profile cannot change](#what-a-profile-cannot-change).

Introspection and codegen against that profile see the overlaid schema, so generate a
client's types with the same `X-BifrostQL-Profile` header the client will send.

When the endpoint loads, every overlay is checked for widening (see below), and a widening
overlay stops the load. Any other problem with an overlay shows up when that profile's schema
is first built, which is on the first request that selects it. A broken overlay is evicted from
the cache and makes every request for that profile fail with the message below, while the base
schema and other profiles keep working. The detail is in the server log.

`bifrost config-validate` checks the `BifrostQL:Profiles` section too: it parses each overlay's
rules, and with `--connection-string` builds each profile's model from the base rules plus its
overlay, reporting a model error or a widening overlay as an error that names the profile:

```bash
bifrost config-validate --config bifrostql.json --connection-string "$BIFROST_CONN"
```

## Errors

A profile problem stops the request before the query runs. The HTTP response has status
`200 OK` (`Content-Type: application/json`) with one entry in `errors` and no `data` (`UseBifrostGraphQL` / `UseBifrostFrontend` also write `"data":null`):

```json
{"errors":[{"message":"Profile requires an additional role."}]}
```

| Situation | `message` |
|---|---|
| The named profile is not registered | `Unknown profile 'x'.` (the name is shown only when it is a plain identifier; otherwise `Unknown profile.`) |
| `requireRole` is set and the caller is not authenticated | `Profile requires authentication.` |
| The caller is authenticated but lacks the role | `Profile requires an additional role.` |
| The profile's metadata overlay is invalid | `The requested profile failed to load.` |

These errors carry no `extensions.code`, and the messages are fixed strings: they never name
the required role. A client that switches profiles should treat any of them as a
configuration or permission error, not something to retry.

## What a profile cannot change

A profile's `modules` cannot remove protection: a profile can only switch modules in the
application band, so any client-chosen profile name, including no name at all, leaves the
security and data-integrity modules in place.

A profile's `metadata` comes after the base rules and replaces any base value for the same key,
so it could relax the rules those modules read. A caller can select any registered profile with
`X-BifrostQL-Profile` or `?profile=` unless `requireRole` gates it, so BifrostQL refuses an
overlay that relaxes any of these rules, and the endpoint does not load:

- **Visibility:** a table or column hidden by the base rules (`visibility: hidden`, or an
  excluded schema) must stay hidden.
- **Tenant isolation:** `tenant-filter`, `tenant-context-key`, `auto-filter` and the other
  tenant keys must keep their base value. Adding a `tenant-filter` or `auto-filter` the base does
  not set is allowed.
- **Soft delete:** `soft-delete`, `soft-delete-by`, `soft-delete-hard-role` and `delete-type`
  must keep their base value. Adding a `soft-delete` the base does not set is allowed.
- **Policy:** every `policy-*` key, `read-requires`, `write-requires`, `writable-values` and
  `deny-mode` must keep its base value, with these tightenings allowed: `policy-read-deny`,
  `policy-write-deny` and `policy-self-deny` may name more columns; `policy-actions` may keep a
  subset of the base's actions, or be added to a table the base leaves without any policy;
  `policy-row-scope`, `policy-write-scope`, `policy-write-when`, `fk-requires`, `read-requires`, `write-requires`
  and `writable-values` may be added where the base sets none; `policy-default: deny` may be added.
- **gRPC writes:** in versions after NuGet `0.4.1326`, `grpc-write` may be set to any value but
  `enabled`, such as `disabled`, which closes the gRPC write methods to the profile's callers. A profile cannot open them, not even with
  `allowWidening`: the base rules must enable the table too.

The error names the profile and each relaxed rule, for example
`Profile 'partner' metadata widens the base rules: dbo.orders.cost_price is hidden in the base and published by the profile`.
Other keys (row ceilings, mutation forms, labels, joins) are not checked.

A profile that must relax one of these rules sets `allowWidening: true`. Do that only on a
profile that callers cannot pick for themselves: one gated by `requireRole`, or one the host
assigns through its identity (a profile stamped by the host's `IBifrostAuthContextFactory`
cannot be swapped by a header).

`requireRole` decides who may *select* a profile. It does not grant any data access of its
own; the caller's grants still decide what each query returns.

## Related

- [Module System](/BifrostQL/guides/modules/): transformers, observers and priority bands.
- [Metadata Key Reference](/BifrostQL/reference/metadata-keys/): every key an overlay can use.
- [Configuration Reference](/BifrostQL/reference/configuration/): the `BifrostQL` section.
