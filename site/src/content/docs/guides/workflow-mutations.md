---
title: "Sidecar Workflow Mutations and Audit Log"
description: "Run multi-step transactional writes in ASP.NET endpoints using BifrostQL's policy engine, guarded state transitions, and a tenant-scoped audit log."
---

Reach for a sidecar workflow endpoint when an action must write several tables in one transaction, run custom C# logic, or return custom HTTP status codes. It's an ASP.NET route hosted beside `/graphql` that injects `IBifrostWorkflowExecutor` to send reads and writes through BifrostQL's security and hook pipeline. On this page, you build an order-placement endpoint with rollback and a membership-renewal endpoint with a guarded state transition and a tenant-scoped audit log.

| Surface | When to pick it | Transaction boundary |
|---|---|---|
| **[Generated mutations](/BifrostQL/guides/mutations/)** | The client supplies the rows, and tenant isolation, row-scope, column-write policy, and `populate` audit values (`created-by`, `updated-by`, `updated-on`) are enough. | A single-row mutation, batch, or one save of a row with its nested rows commits atomically on its own. |
| **[Server operation](/BifrostQL/guides/server-operations/)** (`IBifrostOperation`) | Clients should call the operation as a typed GraphQL field on `/graphql` with C# business logic. | One database transaction wraps every read and write in a mutation operation. |
| **[Metadata-driven workflow](/BifrostQL/guides/workflows/)** | The workflow steps are written in JSON in app metadata (`manual`, `on-mutation`, `on-state-transition`, or scheduled triggers) with no C# route, and the steps don't need calculations because templates can't calculate. | One database transaction wraps all steps of a run. |
| **Sidecar workflow endpoint** (this guide) | You need a custom ASP.NET route (`POST /orders/place`, `POST /workflows/...`) with arbitrary C# logic, external HTTP calls, or custom HTTP status codes. | Only calls made on `tx`, the `RunInTransactionAsync` delegate's parameter, commit or roll back together. Calls on the injected executor commit on their own, even inside the delegate. |

## Prerequisites

Both examples run against one SQL Server database on the same host:

- **Database:** You need the SQL Server `shop` database (`customers`, `products`, `orders`, `order_items`) from the [Quickstart](/BifrostQL/getting-started/), using the default `dbo` schema.
- **Host and sign-in:** Your ASP.NET host should listen on `http://localhost:5000` with JWT bearer authentication configured ([Authentication](/BifrostQL/guides/authentication/)).
- **Order token (`$USER_TOKEN`):** Use a bearer token for any signed-in caller whose token your host accepts and maps to an identity. A token from an issuer with no claim mapper gets HTTP 403. The `shop` tables have no `policy-actions` rules, so any accepted caller can read and write them.

The renewal example later on this page adds its own tables, metadata rules, and tenant tokens.

## Shared host setup

Both endpoints on this page share the same `Program.cs` wiring, so you can start with either example.

Add these `using` lines at the top of `Program.cs`:

```csharp
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Workflows;
using BifrostQL.Server;
```

Register authorization services before `builder.Build()`. Without it, a route with `.RequireAuthorization()` answers HTTP 500:

```csharp
builder.Services.AddAuthorization();
```

Place these two middleware lines before your routes and `app.Run()`. `UseBifrostQL()` resolves the sign-in that authorization needs, so `app.UseAuthorization()` must come after it. In the opposite order, or if you leave it out and ASP.NET inserts it earlier, a protected route answers HTTP 401 even to a valid bearer token:

```csharp
app.UseBifrostQL();
app.UseAuthorization();
```

Define these two helper methods once in `Program.cs`, before any type declarations at the bottom of the file. `GetBifrostUserContextAsync()` projects the signed-in caller into `userContext`, the dictionary of identity values (`tenant_id`, `user_id`, roles, and permissions) that BifrostQL checks on every read and write. Wrapping it in `TryGetUserContextAsync` lets both endpoints share the same identity error handling, and `FindBifrostError` unwraps BifrostQL pipeline errors:

```csharp
static async Task<(IDictionary<string, object?>? Context, IResult? Error)> TryGetUserContextAsync(HttpContext http)
{
    try
    {
        return (await http.GetBifrostUserContextAsync(), null);
    }
    catch (BifrostIdentityRejectedException)
    {
        return (null, Results.StatusCode(StatusCodes.Status403Forbidden));
    }
    catch (BifrostIdentityUnavailableException)
    {
        http.Response.Headers["Retry-After"] = "5";
        return (null, Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
    }
}

static BifrostExecutionError? FindBifrostError(Exception ex)
{
    for (var current = ex; current is not null; current = current.InnerException)
    {
        if (current is BifrostExecutionError error)
            return error;
    }
    return null;
}
```

Place all record and exception class declarations at the bottom of `Program.cs`, because C# requires type declarations after top-level statements.

## Place an order in one transaction

Add a `stock` column with a non-negative `CHECK` constraint to `products` so the database rejects an oversold line. Set starting stock to `5` for Trail tent, `10` for Camp stove, and `2` for Headlamp. Keep the `GO` separator because SQL Server compiles a batch before the new column exists:

```sql
ALTER TABLE products ADD stock INT NOT NULL DEFAULT 0 CONSTRAINT ck_stock CHECK (stock >= 0);
GO
UPDATE products SET stock = CASE id WHEN 1 THEN 5 WHEN 2 THEN 10 ELSE 2 END;
```

The `CHECK` constraint keeps stock from going below zero, though it doesn't stop two concurrent buyers from taking the same stock. If both read `5` and both write `3`, one sale is lost and the `CHECK` constraint doesn't see it. `TransitionAsync` later on this page doesn't fix that, because it guards a state column. To prevent lost stock updates, put a `concurrency-token` on `products` and send back the version you read so the second writer gets `CONFLICT` ([Optimistic concurrency](/BifrostQL/guides/mutations/#optimistic-concurrency)), or write the route as a server operation that locks the row with `LockRowAsync` ([Server Operations](/BifrostQL/guides/server-operations/)).

Add `POST /orders/place` in `Program.cs` before `app.Run()` to create the order, insert each `order_items` row using the new order's key, read the product's current stock, and update `products.stock` inside `RunInTransactionAsync`:

```csharp
app.MapPost("/orders/place", async (
    PlaceOrderRequest request,
    HttpContext http,
    IBifrostWorkflowExecutor bifrost) =>
{
    var (userContext, authError) = await TryGetUserContextAsync(http);
    if (userContext is null)
        return authError!;

    if (request.Lines is not { Length: > 0 } || request.Lines.Any(l => l.Quantity < 1))
        return Results.BadRequest(new { error = "An order needs at least one line, each with a quantity of 1 or more." });

    var ct = http.RequestAborted;

    try
    {
        var orderId = await bifrost.RunInTransactionAsync(async tx =>
        {
            var id = await tx.InsertAsync("orders", new
            {
                customer_id = request.CustomerId,
                region = "west",
                status = "open",
            }, userContext, ct);

            foreach (var line in request.Lines)
            {
                var product = await tx.QuerySingleAsync("products", line.ProductId, userContext, ct)
                    ?? throw new OrderRefusedException($"There is no product {line.ProductId}.");

                await tx.InsertAsync("order_items", new
                {
                    order_id = id,
                    product_id = line.ProductId,
                    quantity = line.Quantity,
                }, userContext, ct);

                var changed = await tx.UpdateAsync("products", new
                {
                    id = line.ProductId,
                    stock = Convert.ToInt32(product["stock"]) - line.Quantity,
                }, userContext, ct);
                if (changed == 0)
                    throw new OrderRefusedException($"You can't change the stock of product {line.ProductId}.");
            }

            return id;
        }, ct);

        return Results.Ok(new { orderId });
    }
    catch (OrderRefusedException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (InvalidOperationException ex) when (FindBifrostError(ex) is { } err
        && err.ErrorCode is BifrostExecutionError.AccessDeniedCode
            or BifrostExecutionError.ConflictCode
            or "CHECK_VIOLATION")
    {
        return err.ErrorCode switch
        {
            BifrostExecutionError.AccessDeniedCode => Results.StatusCode(StatusCodes.Status403Forbidden),
            BifrostExecutionError.ConflictCode => Results.Conflict(new { error = err.Message, code = err.ErrorCode }),
            _ => Results.BadRequest(new { error = err.Message, code = err.ErrorCode }),
        };
    }
}).RequireAuthorization();
```

Add the request records and exception class at the bottom of `Program.cs`:

```csharp
record PlaceOrderLine(int ProductId, int Quantity);
record PlaceOrderRequest(int CustomerId, PlaceOrderLine[] Lines);
class OrderRefusedException(string message) : Exception(message);
```

Notice the `if (changed == 0)` check after updating `products`. An update that matches no row returns `0` and does not throw, so throw yourself when that should roll the transaction back.

In this sample, `region = "west"` and `status = "open"` are fixed values; in a real route, take the region from your customer row or the request. Because `customer_id` comes from the request body, also check that the signed-in caller may place an order for that customer.

### Verify success and rollback

An untouched Quickstart `shop` database starts with `5` rows in `orders` and `7` rows in `order_items`. If yours has changed, compare your counts before and after each request. Send a two-line order for customer `1` buying two Trail tents (`productId: 1`) and one Headlamp (`productId: 3`):

```bash
curl -sS -i -X POST http://localhost:5000/orders/place \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $USER_TOKEN" \
  -d '{"customerId": 1, "lines": [{"productId": 1, "quantity": 2}, {"productId": 3, "quantity": 1}]}'
```

The endpoint returns HTTP 200 with the new order key:

```json
{"orderId": 6}
```

Check the table counts and product stock in SQL before trying the rollback:

```sql
SELECT COUNT(*) FROM orders;
SELECT COUNT(*) FROM order_items;
SELECT id, stock FROM products ORDER BY id;
```

You see `6` orders, `9` order items, and stock `3`, `10`, and `1` for products `1`, `2`, and `3`.

Now send an order where the first line fits (one Trail tent) and the second line asks for five Headlamps when only one is left:

```bash
curl -sS -i -X POST http://localhost:5000/orders/place \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $USER_TOKEN" \
  -d '{"customerId": 1, "lines": [{"productId": 1, "quantity": 1}, {"productId": 3, "quantity": 5}]}'
```

The first line inserts and decrements Trail tent stock inside the transaction, and then the second line's update trips `CHECK (stock >= 0)`. `RunInTransactionAsync` rolls back the entire transaction and rethrows `InvalidOperationException`. Because the endpoint catches `CHECK_VIOLATION`, the caller receives HTTP 400:

```json
{"error": "The change does not satisfy a rule the database checks.", "code": "CHECK_VIOLATION"}
```

Run the same three `SELECT` statements again. The failed order, both line items, and the first stock decrement are gone, leaving `6` orders, `9` items, and stock `3`, `10`, and `1`. The next successful order (such as one Camp stove for customer `1`) gets id `8`, because SQL Server doesn't take back identity number `7` after a rollback.

## Mapping pipeline failures to HTTP responses

Whenever a GraphQL or database pipeline step fails, `IBifrostWorkflowExecutor` throws `InvalidOperationException` whose `InnerException` chain usually contains a `BifrostExecutionError` carrying `ErrorCode`. Walk `ex.InnerException` with `FindBifrostError` so your endpoint branches on `ErrorCode` instead of matching error message text. When the failure isn't a BifrostQL error, `FindBifrostError` returns `null`, and the exception goes on to ASP.NET Core as HTTP 500.

Anything your endpoint doesn't catch or map leaves the route as HTTP 500. `ArgumentException` and `ArgumentNullException` aren't caught by `catch (InvalidOperationException ...)`.

| Failure | Exception or code | HTTP response |
|---|---|---|
| Missing `policy-actions` grant | `InvalidOperationException` with `BifrostExecutionError.AccessDeniedCode` (`"ACCESS_DENIED"`, `Access denied by authorization policy.`) | Return `403`, or reject up front with a pre-flight gate. |
| Database constraint violation (such as `CHECK`) | `InvalidOperationException` with `"CHECK_VIOLATION"` (`The change does not satisfy a rule the database checks.`) | Return `400`. |
| Lost `TransitionAsync` race or duplicate key | `InvalidOperationException` with `BifrostExecutionError.ConflictCode` (`"CONFLICT"`) | Return `409`. |
| Input type or validation mismatch (such as a string for an integer column) | `InvalidOperationException` (may have no `BifrostExecutionError`) | Return `400` if validated before the write; otherwise it exits as `500`. |
| Composite-key or keyless table in `QuerySingleAsync` | `InvalidOperationException` (the `_primaryKey` query fails) | It exits as `500`; fix the endpoint code. |
| Blank table name, unknown column (such as `'nope' is not a column of 'products'. (Parameter 'name')`), or composite-key or unknown state column in `TransitionAsync` | `ArgumentException` (`ArgumentNullException` for null `id` or `userContext`), thrown before any query | It exits as `500`; fix the endpoint code. |

## State transitions with an audit row

When a workflow changes a status column that another request might move at the same time, `UpdateAsync` overwrites whatever is in the row. Use `TransitionAsync` instead. It sends only the primary key and the state column, adding `WHERE state_column = From` so the update fails with `CONFLICT` if another writer moved the row first.

### Set up

Add `organization_memberships`, `payments`, and `audit_log` to the `shop` database and seed four expired memberships (three in tenant `1` and one in tenant `2`):

```sql
CREATE TABLE organization_memberships (membership_id INT IDENTITY PRIMARY KEY, tenant_id INT NOT NULL, status NVARCHAR(20) NOT NULL);
CREATE TABLE payments (id INT IDENTITY PRIMARY KEY, tenant_id INT NOT NULL, membership_id INT NOT NULL, amount DECIMAL(10,2) NOT NULL CHECK (amount > 0));
CREATE TABLE audit_log (audit_id INT IDENTITY PRIMARY KEY, tenant_id INT NULL, actor_user_id NVARCHAR(100) NULL, action NVARCHAR(200) NOT NULL, entity_type NVARCHAR(200) NOT NULL, entity_id NVARCHAR(200) NOT NULL, summary NVARCHAR(400) NULL, created_at DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME());
INSERT INTO organization_memberships (tenant_id, status) VALUES (1,'expired'),(1,'expired'),(2,'expired'),(1,'expired');
```

The same `organization_memberships` and `audit_log` tables also exist in `src/BifrostQL.UI/Schemas/org-model.sql` for SQLite, where the seed file includes additional audit rows.

Add these three rules to the `BifrostQL:Metadata` array in `appsettings.json`, one string per rule. A name in brackets after an action matches a role or a permission. These rules scope all three tables by tenant, require `renewer` to update a membership, and restrict `audit_log` inserts to the server-only `workflow.audit` grant:

```json
{
  "BifrostQL": {
    "Metadata": [
      "dbo.organization_memberships { tenant-filter: tenant_id; policy-actions: read, update[renewer] }",
      "dbo.payments { tenant-filter: tenant_id }",
      "dbo.audit_log { tenant-filter: tenant_id; auto-filter: tenant_id:tenant_ids; policy-actions: read, create[workflow.audit] }"
    ]
  }
}
```

Restart the host after changing the tables or the metadata rules so BifrostQL reloads both.

If any metadata rule is invalid (for example, a malformed `policy-actions` or `tenant-filter` rule on `dbo.audit_log`), the web host process still starts, and BifrostQL serves nothing on that endpoint. Every request gets HTTP 200 with one error: `The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.` Check the server log for the table, key, and reason.

These rules protect `audit_log`, though they don't force callers to use the renewal endpoint. Because Ana holds `renewer`, she can still run a regular `update` on `organization_memberships` through `/graphql` with no payment and no audit entry, and `payments` has no `policy-actions` rule at all. To force callers through the endpoint, use `policy-actions: read, update[workflow.renew]` on `dbo.organization_memberships` and `policy-actions: read, create[workflow.renew]` on `dbo.payments`. In the endpoint, check that the caller holds `renewer`, then perform the writes with a context that also holds `workflow.renew`, built the same way as `auditContext` below.

BifrostQL ignores a raw `tenant_id` claim on a bearer token. Make sure your claim mapper or `user-context-function` ([Authentication](/BifrostQL/guides/authentication/)) populates `tenant_id`, `tenant_ids`, and `user_id` in `userContext`. Without `tenant_id` in `userContext`, querying or writing `audit_log` fails with `Tenant context required but not found. Expected 'tenant_id' in user context for table 'dbo.audit_log'.` (`ACCESS_DENIED`).

Prepare three bearer tokens for this example. Neither Ana nor Carl may hold the role or permission named by `policy-admin-role`, because that grant passes every bracketed rule:

- **`$ANA_TOKEN`:** Ana signs in as tenant `1` with role `renewer`.
- **`$CARL_TOKEN`:** Carl signs in as tenant `1` without role `renewer`.
- **`$TENANT2_TOKEN`:** A second tenant user signs in as tenant `2`.

### Add the renewal endpoint

This route uses the middleware and helpers from [Shared host setup](#shared-host-setup). Add these two extra `using` lines at the top of `Program.cs`:

```csharp
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
```

Register `POST /workflows/membership/renew` before `app.Run()`. Before writing the audit row, `PolicyIdentity.ExtractPermissions` copies the caller's grants and adds `workflow.audit` for that one insert while the caller's own context stays unchanged:

```csharp
app.MapPost("/workflows/membership/renew", async (
    RenewMembershipRequest request,
    HttpContext http,
    IBifrostWorkflowExecutor bifrost) =>
{
    // 1. Project identity from the authenticated request through the shared helper.
    var (userContext, authError) = await TryGetUserContextAsync(http);
    if (userContext is null)
        return authError!;

    var ct = http.RequestAborted;

    try
    {
        // 2. Enforce business rules that policy metadata can't express.
        var membership = await bifrost.QuerySingleAsync(
            "organization_memberships", request.MembershipId, userContext, ct);
        if (membership is null)
            return Results.NotFound(); // tenant-filter already scoped the read

        var status = membership["status"]?.ToString();
        if (!string.Equals(status, "expired", StringComparison.OrdinalIgnoreCase))
            return Results.BadRequest(new { error = "Only expired memberships can be renewed." });

        // 3. Copy the caller's grants and add workflow.audit for this one insert;
        //    the caller's own context stays unchanged.
        var auditContext = UserContexts.Copy(userContext);
        auditContext[MetadataKeys.Auth.DefaultPermissionsContextKey] =
            PolicyIdentity.ExtractPermissions(userContext).Append("workflow.audit").ToArray();

        var tenantId = Convert.ToInt32(userContext["tenant_id"]);

        // 4. Transition the state with a guarded update, record the payment, and write
        //    the audit entry in one transaction.
        var paymentId = await bifrost.RunInTransactionAsync(async tx =>
        {
            await tx.TransitionAsync(
                new WorkflowTransition("organization_memberships", request.MembershipId, "status", "expired", "active"),
                userContext,
                ct);

            var payment = await tx.InsertAsync("payments", new
            {
                tenant_id = tenantId,
                membership_id = request.MembershipId,
                amount = request.Amount,
            }, userContext, ct);

            await tx.InsertAsync("audit_log", new
            {
                tenant_id = tenantId,
                actor_user_id = userContext["user_id"],
                action = "membership.renewed",
                entity_type = "organization_memberships",
                entity_id = request.MembershipId.ToString(),
                summary = $"Membership {request.MembershipId} renewed by payment {payment}",
            }, auditContext, ct);

            return payment;
        }, ct);

        return Results.Ok(new { paymentId });
    }
    catch (InvalidOperationException ex) when (FindBifrostError(ex) is { } err
        && err.ErrorCode is BifrostExecutionError.ConflictCode
            or BifrostExecutionError.AccessDeniedCode
            or "CHECK_VIOLATION")
    {
        return err.ErrorCode switch
        {
            BifrostExecutionError.ConflictCode => Results.Conflict(new { error = err.Message, code = err.ErrorCode }),
            BifrostExecutionError.AccessDeniedCode => Results.StatusCode(StatusCodes.Status403Forbidden),
            _ => Results.BadRequest(new { error = err.Message, code = err.ErrorCode }),
        };
    }
}).RequireAuthorization();
```

Add `RenewMembershipRequest` at the bottom of `Program.cs` alongside any other type declarations:

```csharp
record RenewMembershipRequest(int MembershipId, decimal Amount);
```

Watch column types against `userContext` strings: `actor_user_id` is text (`NVARCHAR`), so the string from `userContext["user_id"]` fits directly, while `tenant_id` is an integer column and `userContext["tenant_id"]` is a string. Converting it with `Convert.ToInt32(userContext["tenant_id"])` avoids an HTTP 500 failure (`Argument 'insert' has invalid value. In field 'tenant_id': [Expected type 'Int', found "1".]`) that rolls back the transaction. Also note that `CONFLICT` can come from either a lost `TransitionAsync` race or a duplicate key on `payments`, so returning `err.Message` and `err.ErrorCode` covers both.

### Verify the renewal endpoint and audit trail

Call the renewal endpoint as Ana (`$ANA_TOKEN`) to renew membership `1`:

```bash
curl -sS -i -X POST http://localhost:5000/workflows/membership/renew \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $ANA_TOKEN" \
  -d '{"membershipId": 1, "amount": 99}'
```

The endpoint returns HTTP 200 with `{"paymentId": 1}`. Query `audit_log` through `/graphql` as Ana to confirm the audit entry was written and scoped to tenant `1`:

```bash
curl -sS -X POST http://localhost:5000/graphql \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $ANA_TOKEN" \
  -d '{"query":"{ audit_log(filter: { action: { _eq: \"membership.renewed\" } }) { data { action entity_type entity_id summary created_at } } }"}'
```

The response contains the new audit row with the summary the endpoint wrote:

```json
{
  "data": {
    "audit_log": {
      "data": [
        {
          "action": "membership.renewed",
          "entity_type": "organization_memberships",
          "entity_id": "1",
          "summary": "Membership 1 renewed by payment 1",
          "created_at": "2026-12-31T21:36:29.8903068"
        }
      ]
    }
  }
}
```

Check the endpoint's refusal and rollback paths next:

- **Repeat renewal:** Calling the endpoint again with `$ANA_TOKEN` for membership `1` returns HTTP 400 with `{"error": "Only expired memberships can be renewed."}`.
- **Other tenant:** Calling it with `$ANA_TOKEN` for membership `3` (which belongs to tenant `2`) returns HTTP 404 because `tenant-filter` scoped `QuerySingleAsync`.
- **Tripped database rule:** Sending `{"membershipId": 2, "amount": 0}` with `$ANA_TOKEN` trips `CHECK (amount > 0)` and rolls back the transition. Membership `2` stays `expired` with no payment or audit row, and the endpoint returns HTTP 400 with `{"error": "The change does not satisfy a rule the database checks.", "code": "CHECK_VIOLATION"}`.
- **Missing grant:** Calling the endpoint for membership `4` (`{"membershipId": 4, "amount": 5}`) with `$CARL_TOKEN` fails with HTTP 403 and leaves membership `4` `expired` because Carl doesn't hold `renewer`.

Verify that direct client inserts into `audit_log` are blocked by sending a GraphQL `insert` mutation as Ana:

```bash
curl -sS -X POST http://localhost:5000/graphql \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $ANA_TOKEN" \
  -d '{"query":"mutation { audit_log(insert: { tenant_id: 1, action: \"manual.test\", entity_type: \"organization_memberships\", entity_id: \"1\" }) }"}'
```

Because Ana's token doesn't carry `workflow.audit`, `/graphql` returns HTTP 200 with `"audit_log": null` and `ACCESS_DENIED`:

```json
{
  "data": { "audit_log": null },
  "errors": [
    {
      "message": "Access denied by authorization policy.",
      "extensions": { "code": "ACCESS_DENIED" }
    }
  ]
}
```

Confirm tenant isolation on `audit_log` by running the same audit query with `$TENANT2_TOKEN`:

```bash
curl -sS -X POST http://localhost:5000/graphql \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $TENANT2_TOKEN" \
  -d '{"query":"{ audit_log(filter: { action: { _eq: \"membership.renewed\" } }) { data { action entity_type entity_id summary created_at } } }"}'
```

Tenant `2` receives an empty data list:

```json
{
  "data": {
    "audit_log": {
      "data": []
    }
  }
}
```

After all of these checks, only membership `1` is `active`. Memberships `2`, `3`, and `4` stay `expired`, and both `payments` and `audit_log` hold just the one row from the first renewal.

## Shared permission checks

A sidecar endpoint shouldn't reimplement table authorization. BifrostQL's server-side policy engine (covered in [Authorization](/BifrostQL/guides/authorization/) and [Module System](/BifrostQL/guides/modules/)) applies to sidecar endpoints in two ways:

1. **Automatically through the pipeline:** Every `InsertAsync`, `UpdateAsync`, `DeleteAsync`, and `TransitionAsync` call runs the table's mutation policy check, and `QuerySingleAsync` runs its read rules. If the caller lacks `update` on `organization_memberships`, the write fails just like a direct GraphQL mutation.
2. **Up front with a pre-flight gate:** When you want to reject the whole operation before running earlier steps, inject `IPolicyGateAccessor` (registered scoped by `AddBifrostQL`) as a handler parameter. Passing the `userContext` you already projected avoids projecting the caller twice. Calling `GetAsync` loads the endpoint's `IDbModel` on demand:

```csharp
app.MapPost("/workflows/membership/renew", async (
    RenewMembershipRequest request,
    HttpContext http,
    IBifrostWorkflowExecutor bifrost,
    IPolicyGateAccessor policyGates) =>
{
    var (userContext, authError) = await TryGetUserContextAsync(http);
    if (userContext is null)
        return authError!;

    var gate = await policyGates.GetAsync(userContext, http.RequestAborted);
    if (!gate.CanAct("dbo.organization_memberships", PolicyAction.Update).Allowed)
        return Results.StatusCode(StatusCodes.Status403Forbidden);

    // ... run the workflow steps
}).RequireAuthorization();
```

If you already hold an `IDbModel` (for example, inside a test), you can evaluate the policy directly with `PolicyConfigCollector`, `PolicyIdentity`, and the stateless `PolicyEvaluator`. Use the schema-qualified `GetTableFromDbName(schema, name)` overload so a table name defined in two schemas stays unambiguous:

```csharp
var table = model.GetTableFromDbName("dbo", "organization_memberships");
var policy = PolicyConfigCollector.FromTable(table);
var identity = PolicyIdentity.FromUserContext(userContext);
var evaluator = new PolicyEvaluator(); // stateless; safe to share as a singleton
if (!evaluator.CanAct(policy, PolicyAction.Update, identity).Allowed)
    return Results.StatusCode(StatusCodes.Status403Forbidden);
```

Both paths evaluate the same `TablePolicy` and `PolicyEvaluator` (including its `policy-admin-role` grant bypass) that the mutation pipeline uses. A permission change in a table's `policy-*` metadata therefore applies to raw CRUD and every workflow endpoint at once.

If a workflow needs an operation-level permission that no table policy expresses (such as a `members:manage` claim deciding who may renew), check the caller's `permissions` claim inside the endpoint. Keep table and row authorization in the policy engine and use claim checks only for operation-level gates.

Don't force multi-step workflows into a custom `IMutationTransformer`. A transformer intercepts one mutation in flight for cross-cutting rules such as tenant scope, soft delete, or policy checks. A sidecar endpoint composes several mutations explicitly in C#.

### Caller identity and `GetBifrostUserContextAsync()`

`GetBifrostUserContextAsync()` projects the request's principal into `userContext`. It doesn't enforce authentication on its own, so an unauthenticated request produces an empty context. Tables with tenant metadata or `policy-actions` deny an empty context, while tables without either stay open, so always protect the route with `.RequireAuthorization()` or an explicit `IsAuthenticated` check.

`TryGetUserContextAsync` above handles both identity exceptions that `GetBifrostUserContextAsync()` can throw:

- **`BifrostIdentityRejectedException`:** BifrostQL throws this when an authenticated principal can't be identified, such as a token from an OIDC issuer with no registered claim mapper or a principal without a subject claim. Catch it and return HTTP 403, matching the GraphQL, frontend, binary, and chat mounts. Its message is a constant (`"The caller identity is not accepted by this deployment."`) with no issuer or claim detail.
- **`BifrostIdentityUnavailableException`:** BifrostQL throws this when a server dependency fails during identity projection, such as an unreachable database or exhausted pool behind `user-context-function` or a grant resolver. Catch it and return HTTP 503 with a `Retry-After` header so the client retries instead of treating the caller as refused.

## The audit log

The audit trail is a tenant-scoped BifrostQL table (`audit_log`). It's append-only by convention: workflow endpoints insert rows, and nothing updates or deletes them.

| Column | Purpose |
|--------|---------|
| `audit_id` | The primary key of the audit entry. |
| `tenant_id` | The owning tenant id used for tenant filtering. |
| `actor_user_id` | The caller who performed the action, which the endpoint writes from `userContext["user_id"]`. |
| `action` | The named operation, such as `membership.renewed`, `membership.role_changed`, `payment.recorded`, or `invitation.sent`. |
| `entity_type` | The table targeted by the action. |
| `entity_id` | The primary key of the affected row. |
| `summary` | A human-readable description of what happened. |
| `created_at` | The timestamp when the action happened. |

### What to audit

Write an `audit_log` row for operations that change business state or privileges:

- **Status changes:** Lifecycle transitions such as `membership.status_changed`, `membership.renewed`, or `attendee.checked_in` belong in the audit log.
- **Payment edits:** Financial actions such as `payment.recorded` or `payment.refunded` need a named audit entry.
- **Role changes:** Privilege updates such as `membership.role_changed` leave a trail of who changed what.
- **Admin actions:** Elevated operations that regular members can't perform, such as `member.removed` or `tenant.settings_changed`, belong in `audit_log`.

Plain single-row CRUD edits don't need an `audit_log` row when table audit columns cover them. The [Multi-Tenant Org Model](/BifrostQL/guides/org-model/) guide uses columns named `created_by`, `updated_by`, and `updated_at`, filled by the `populate` metadata values `created-by`, `updated-by`, and `updated-on`.

### Scope and lock down the audit log

The `dbo.audit_log` rule in the renewal set-up above combines tenant scoping with append-only permissions (swap `dbo` for `public` on PostgreSQL or `main` on SQLite).

In versions after NuGet `0.4.1326`, `audit_log` on a host where any table has a `state-column`, and every table that `state-audit-table` names, is closed to API callers until a base rule names it without a wildcard and lists the action:

- `read` opens reading and `create` opens inserts, each on its own, and a bracketed grant such as `create[workflow.audit]` opens the action for its holders.
- `update` and `delete` stay refused with `ACCESS_DENIED` whatever the rule lists.
- A profile can narrow the rule and never widens it, and each endpoint of the host needs its own rule.

The `dbo.audit_log` rule on this page already opens what the page uses. Once `audit_log` is opened for reading, with `tenant-filter: tenant_id` and `auto-filter: tenant_id:tenant_ids`, these hold:

- **Clients can query it through `/graphql`:** Queries such as `{ audit_log { data { action summary created_at } } }` support filtering, sorting, and joins with no custom resolver code. This page creates no users table, though when your database has one (such as `app_users`) with a foreign key from `audit_log`, GraphQL queries can join `actor_user_id` to it directly.
- **Tenant scoping runs automatically:** `tenant-filter` pins every read to the caller's active `tenant_id`, and `auto-filter` AND-composes an `IN` clause against the caller's `tenant_ids` membership set. A missing tenant context fails closed, so a caller can never read another tenant's audit rows.

Every write on `IBifrostWorkflowExecutor` runs through the mutation policy check with the `userContext` you pass, and every read goes through the read rules. There is no workflow bypass. Do **not** set `policy-actions: read` alone on `audit_log`. Whenever `policy-actions` lists any action, every unlisted action (`create`, `update`, `delete`) is denied for every caller, admins included, so your endpoint's `InsertAsync("audit_log", ...)` fails with `ACCESS_DENIED`. Only engine-owned audit writes (a declarative workflow's `audit` step and the state-transition audit row) pass an action the list omits.

Adding `create[workflow.audit]` to `policy-actions` keeps `audit_log` append-only and blocks direct client inserts while letting sidecar endpoints write:

- **Reads (`read`):** Any authenticated tenant member can read `audit_log`, scoped by `tenant-filter` and `auto-filter`.
- **Updates and deletes:** Both actions are unlisted, so they're refused for everyone, including holders of `:root { policy-admin-role }`.
- **Creates (`create[workflow.audit]`):** Direct client mutations lack `workflow.audit` and are refused. Inside the sidecar endpoint, `UserContexts.Copy(userContext)` copies the context and adds `"workflow.audit"` to `permissions`, keeping `tenant_id` and `user_id` intact. Callers holding `:root { policy-admin-role }` also satisfy a bracketed grant, so assign `policy-admin-role` only to trusted administrators.

Whoever may `create` can write any row into the audit table, with any `action` and `entity_id`. State transitions need no `create`; see [Commit the audit row with the transition](/BifrostQL/guides/state-machines/#commit-the-audit-row-with-the-transition).

## Transaction behavior and limits

`AddBifrostQL` and `AddBifrostEndpoints` register `IBifrostWorkflowExecutor` automatically as a singleton, along with `IWorkflowDataExecutor` (the smaller interface that the JSON workflow runner uses). Outside `RunInTransactionAsync`, every call opens its own connection and commits on its own. Inside `RunInTransactionAsync`, every call on the `IWorkflowTransaction` parameter shares one connection and one transaction, with these rules:

- **Only calls through `tx` roll back:** Database calls on `tx` commit or roll back together. Calls made on the injected executor commit on their own even inside the delegate, and external side effects such as sending an email or charging a payment provider don't roll back.
- **Commit and throw rules:** The transaction commits when your delegate returns and no write failed. If your delegate throws, the transaction rolls back and rethrows your exception unchanged. An update that matches no row returns `0` and does not throw, so throw from your delegate when that should roll back.
- **Keep slow calls outside the transaction:** Rows written in a transaction stay locked until it ends, so make external HTTP calls before or after `RunInTransactionAsync`.
- **A transaction reads its own writes:** A `QuerySingleAsync` call inside `RunInTransactionAsync` sees rows inserted or updated earlier in the same transaction.
- **Calls are serialized:** Calls on `IWorkflowTransaction` run one at a time even if started concurrently, and any call made after the transaction ends is refused.
- **Every call runs the full pipeline:** Tenant filters, policy checks, state machines, and hooks run on each call using the `userContext` passed to that call. Post-commit observers run once after commit and never run when a transaction rolls back.
- **A failed write dooms the transaction:** Catching a failed write's exception inside your `RunInTransactionAsync` delegate doesn't preserve earlier steps. `RunInTransactionAsync` still rolls back and throws `InvalidOperationException` (`A statement inside the operation failed, so the operation was rolled back.`) wrapping the write's error.
- **Approval-gated tables are refused:** A write to an [approval-gated](/BifrostQL/guides/approval-workflows/) table is refused inside a transaction because approval-gated writes queue for approval rather than applying immediately.
- **Operation ids aren't used:** A request's [operation id](/BifrostQL/guides/mutations/#operation-ids) names a single self-committing write, so transactions ignore it. Any table with `operation-id: required` refuses every write inside `RunInTransactionAsync`.
- **Multi-endpoint hosts match by path:** On a host with more than one registered GraphQL endpoint, the executor resolves tables against the endpoint matching the request's `PathBase` or `Path`. It refuses an unmatched path instead of falling back to the first endpoint.

## Reference

### `IBifrostWorkflowExecutor` methods

Every method executes through the BifrostQL pipeline and takes an optional `CancellationToken`. Pass `http.RequestAborted` so an abandoned HTTP request stops issuing writes. `IWorkflowTransaction` exposes the same query and write methods with `InsertAsync` returning the new key (`Task<object?>`), plus `DeleteAsync`.

| Method | Return type | Behavior and exceptions |
|---|---|---|
| `QuerySingleAsync(string table, object id, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)` | `Task<IDictionary<string, object?>?>` | It reads one row by `_primaryKey: [id]` and returns a dictionary keyed by GraphQL column name, or `null` when missing or scoped out. It throws `ArgumentException` for blank `table`, `ArgumentNullException` for null `id` or `userContext`, and `InvalidOperationException` on pipeline errors. Tables with no primary key or a composite primary key also throw `InvalidOperationException` because `_primaryKey` always passes one value. |
| `InsertAsync(string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)` | `Task` (`Task<object?>` on `IWorkflowTransaction`) | It inserts one row from an anonymous object, POCO, or `IDictionary<string, object?>` matched by DB or GraphQL column name. On `IWorkflowTransaction`, it returns the inserted row's key. It throws `ArgumentException` for blank `table`, empty `values`, or unknown columns, and `InvalidOperationException` on policy, validation, or database errors. |
| `UpdateAsync(string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)` | `Task<int>` | It updates one row through the mutation pipeline and returns rows changed (`0` when no row matches the key or none is writable by the caller). It throws the same argument and pipeline exceptions as `InsertAsync`. |
| `DeleteAsync(string table, object key, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)` (`IWorkflowTransaction` only) | `Task<int>` | It deletes the row named by the key columns and returns rows affected. On tables with a soft-delete column, it performs a soft delete. |
| `TransitionAsync(WorkflowTransition transition, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)` | `Task` | It sends only the primary key and `StateColumn` (`From` to `To`), adding `stateColumn = From` to the `UPDATE` `WHERE` clause. It throws `ArgumentException` before any query if the table lacks a single-column primary key or `StateColumn` isn't on the table. It throws `InvalidOperationException` with `CONFLICT` in its `InnerException` chain if another writer moved the row first. |
| `RunInTransactionAsync<T>(Func<IWorkflowTransaction, Task<T>> work, CancellationToken cancellationToken = default)` | `Task<T>` | It runs `work` with every call on its `IWorkflowTransaction` parameter in one database transaction; see [Transaction behavior and limits](#transaction-behavior-and-limits) for commit, rollback, and error rules. |

### Worked-example files

| File | Purpose |
|------|---------|
| `src/BifrostQL.UI/Schemas/org-model.sql` | This file defines the SQLite schema, including `organization_memberships` and `audit_log`. |
| `src/BifrostQL.UI/Schemas/org-model-seed-sample.sql` | This file seeds the SQLite tables, including sample `audit_log` rows. |
| `src/BifrostQL.UI/Schemas/org-model-postgres-seed-sample.sql` | This file combines the PostgreSQL schema and seed rows. |
| `tests/BifrostQL.Core.Test/Integration/Modules/WorkflowAuditCompositionTests.cs` | These integration tests cover `audit_log` queries, multi-tenant filtering, and missing tenant context. |

## Related

- [Server Operations](/BifrostQL/guides/server-operations/): transactional application-defined GraphQL fields on `/graphql`.
- [Mutations](/BifrostQL/guides/mutations/): single-row CRUD, `<t>_batch`, `save`, `sync`, `delta`, and operation ids.
- [Metadata-Driven Database Workflows](/BifrostQL/guides/workflows/): declarative multi-step workflows in app metadata with manual, mutation, transition, or scheduled triggers.
- [Authentication](/BifrostQL/guides/authentication/): JWT bearer setup, claim mappers, and `user-context-function` for `tenant_id`, `tenant_ids`, and `user_id`.
- [BifrostQL Authorization](/BifrostQL/guides/authorization/): `policy-actions`, grant brackets, and `IPolicyGateAccessor`.
- [BifrostQL Modules](/BifrostQL/guides/modules/): `tenant-filter`, `auto-filter`, and transformer priority bands.
- [Approval Workflows](/BifrostQL/guides/approval-workflows/): approval-gated tables and why transactions refuse writes to them.
- [Multi-Tenant Organization Data Model](/BifrostQL/guides/org-model/): the seven-table org model, canonical claims, and audit columns.
