---
title: "Declarative App-Metadata Workflows in BifrostQL"
description: "Define multi-step database workflows in BifrostQL app-metadata JSON with manual, mutation, transition, and scheduled triggers and templates."
---

BifrostQL workflows are declarative operation sequences stored in the app-metadata overlay JSON. A workflow is a named list of query, mutation, transition, audit, and control steps that the server runs in order. Use a declarative workflow when the sequence fits in JSON; use a [sidecar workflow endpoint](/BifrostQL/guides/workflow-mutations/) when you need procedural C# logic, or a [server operation](/BifrostQL/guides/server-operations/) when clients should call it as a field on `/graphql`.

Every data step (`query`, `mutation`, `transition`, and `audit`) runs through the same BifrostQL executor used by direct GraphQL requests, so tenant filters, authorization policy, state-machine validation, and audit behavior still apply. The steps of a run share one database transaction: when a step fails or the run is cancelled, nothing the run wrote is kept, including steps its trace reports as succeeded (from v0.4.56; in v0.4.55 and earlier each step commits on its own). This holds for every trigger. Rows a run writes stay locked until it ends, and a write to an [approval-gated](/BifrostQL/guides/approval-workflows/) table fails the run, because it is queued for approval rather than applied; so does a write to a table with `operation-id: required`. A host that replaces the runner's `IWorkflowDataExecutor` with its own gets one transaction only if that executor implements `ITransactionalWorkflowExecutor`.

## Definition shape

Add workflows to the root `workflows` array in app metadata:

```json
{
  "workflows": [
    {
      "name": "record-payment",
      "trigger": { "type": "manual" },
      "inputs": {
        "type": "object",
        "required": ["invoiceId", "amountCents"]
      },
      "steps": [
        {
          "name": "invoice",
          "type": "query",
          "payload": {
            "table": "dues_invoices",
            "id": "{{ inputs.invoiceId }}",
            "required": true
          },
          "output": "invoice"
        },
        {
          "name": "payment",
          "type": "mutation",
          "payload": {
            "table": "dues_payments",
            "action": "insert",
            "values": {
              "tenant_id": "{{ steps.invoice.tenant_id }}",
              "invoice_id": "{{ inputs.invoiceId }}",
              "amount_cents": "{{ inputs.amountCents }}"
            }
          }
        }
      ]
    }
  ]
}
```

Property names in workflow JSON are camelCase and case-sensitive. Each workflow declares a unique `name` (matched case-insensitively), a `trigger`, optional `inputs` and `outputs`, and a non-empty `steps` array with unique step names.

If `inputs.required` lists input keys, `IWorkflowRunner.RunAsync` verifies before running any step that every named key is present and non-null in the caller's `inputs` dictionary. A missing or null required key fails the run with code `invalid_input`.

When `WorkflowConfigCollector.FromJson` or `WorkflowConfigCollector.FromOverlay` encounters a missing or duplicate workflow name, an unsupported trigger or step type, an empty `steps` list, a duplicate step name, or missing required step payload fields, it throws `InvalidOperationException` with the message `Invalid workflow metadata.`.

### Template resolution

Templates in the form `{{ inputs.name }}` and `{{ steps.output.column }}` are resolved before each step runs:

- **Whole-string matching:** A string is resolved as a template only when its trimmed value starts with `{{` and ends with `}}`. Templates embedded inside a larger string are kept as literal text.
- **Type preservation:** A resolved template returns its underlying CLR value rather than converting it to a string, so numeric values such as `amountCents` remain numeric and booleans remain booleans. Literal JSON numbers preserve integer (`long`) or floating-point (`double`) types.
- **Supported roots:** `inputs.<name>` (including nested dictionaries such as `inputs.entityKey.member_id`) and `steps.<output>.<column>`, where `<output>` matches a prior step's `output` name. Both roots are case-insensitive.
- **Missing outputs:** If the named step did not run (such as inside an untaken branch) or a key along the path is missing, the template resolves to `null`.
- **Malformed templates:** A template with fewer than two dot-separated segments (such as `{{ inputs }}`) or an unknown root (such as `{{ input.invoiceId }}`) raises `BifrostExecutionError` during resolution. The runner catches it, logs it at warning level through `BifrostErrorSink`, and fails the step with code `step_failed`.

## Step types

| Type | Required payload fields | Optional payload fields | Output |
|---|---|---|---|
| `query` | `table`, `id` (`table` validated at load; `id` required at runtime) | `required` (`bool`, default `false`) | Row dictionary or `null` |
| `mutation` | `table`, `values` | `action` (`"insert"` or `"update"`, default `"update"`), `required` (`bool`, default `false`, for an update) | Resolved `values` dictionary |
| `transition` | `table`, `id`, `stateColumn`, `from`, `to` (`table`, `from`, `to` validated at load; `id`, `stateColumn` required at runtime) | — | Copy of the row with `stateColumn` set to `to` |
| `policy-check` | `table`, `action` | `allowed` (`bool`) | `true` |
| `audit` | `action`, `entityType`, `entityId` | `summary`, `tenantId`, `actorUserId`, `createdAt` | Inserted `audit_log` dictionary |
| `branch` | `condition` | `then` (step array), `else` (step array) | Last inline step's output or `null` |
| `parallel` | `steps` (step array) | — | Array of branch outputs in definition order |

### `query`

Reads one row by primary key through `IWorkflowDataExecutor.QuerySingleAsync`. If `required` is `true` and no row is returned, the step fails with code `not_found`.

```json
{
  "name": "invoice",
  "type": "query",
  "payload": {
    "table": "dues_invoices",
    "id": "{{ inputs.invoiceId }}",
    "required": true
  },
  "output": "invoice"
}
```

### `mutation`

Inserts or updates a row through the generated GraphQL mutation pipeline. `action` accepts `"insert"` or `"update"` (case-insensitive) and defaults to `"update"` when omitted; any other value fails with `step_failed`.

An update that finds no row, because the key does not exist or the caller may not write it, passes and the run goes on. Set `"required": true` when the row must be there: the step then fails with code `not_found`, and nothing the run wrote is kept.

```json
{
  "name": "payment",
  "type": "mutation",
  "payload": {
    "table": "dues_payments",
    "action": "insert",
    "values": {
      "tenant_id": "{{ steps.invoice.tenant_id }}",
      "invoice_id": "{{ inputs.invoiceId }}",
      "amount_cents": "{{ inputs.amountCents }}"
    }
  }
}
```

### `transition`

Reads the current row, checks that `stateColumn` holds `from` (case-insensitive; otherwise the step fails with `not_found`), then writes only the key and the state column through `IWorkflowDataExecutor.TransitionAsync`, letting the state-machine validator decide whether the transition is allowed. The table needs a single-column primary key. The UPDATE matches only while the row still holds `from`: if another write moved it between the read and the write, nothing is written and the step fails with code `conflict`. Columns the update input leaves out (computed, blind-index) are never sent back.

```json
{
  "name": "activate-member",
  "type": "transition",
  "payload": {
    "table": "members",
    "id": "{{ inputs.memberId }}",
    "stateColumn": "status",
    "from": "pending",
    "to": "active"
  },
  "output": "member"
}
```

### `policy-check`

Checks only the static step payload: it verifies that `table` and `action` strings are present and fails with `step_failed` if `"allowed": false` is set, otherwise returning `true`. It does not receive `userContext` and does not call `PolicyEvaluator` or read `TablePolicy`.

Table and column policies are still enforced on every `query`, `mutation`, `transition`, and `audit` step by the GraphQL pipeline. To reject a workflow up front before any write runs, check permissions in C# with `IPolicyGateAccessor` before calling `IWorkflowRunner.RunAsync`.

```json
{
  "name": "check-payment-intent",
  "type": "policy-check",
  "payload": {
    "table": "dues_payments",
    "action": "insert",
    "allowed": true
  }
}
```

### `audit`

Inserts a row into `audit_log` through `IWorkflowDataExecutor.InsertAsync`. `action`, `entityType`, and `entityId` map to `action`, `entity_type`, and `entity_id` (converted to string); optional `summary`, `tenantId`, `actorUserId`, and `createdAt` map to `summary`, `tenant_id`, `actor_user_id`, and `created_at`. The insert runs as the engine: it keeps the caller's tenant and identity claims, but the `audit_log` policy's action allow-list does not apply to it, so an `audit_log { policy-actions: read }` table that refuses client inserts still records the step.

```json
{
  "name": "audit",
  "type": "audit",
  "payload": {
    "action": "payment.recorded",
    "entityType": "dues_payments",
    "entityId": "{{ inputs.invoiceId }}",
    "summary": "{{ inputs.summary }}",
    "tenantId": "{{ steps.invoice.tenant_id }}",
    "actorUserId": "{{ inputs.actorUserId }}",
    "createdAt": "{{ inputs.createdAt }}"
  },
  "output": "audit"
}
```

### `branch`

Runs inline steps from `then` or `else` based on `condition`. `condition` accepts either a JSON boolean (`true` or `false`) or an object of the form `{ "equals": { "left": <value>, "right": <value> } }`. `left` and `right` resolve templates and compare with exact string equality (`Equals(left?.ToString(), right?.ToString())`). Any other condition shape fails with `step_failed`.

If the selected branch (`then` or `else`) is omitted, the step succeeds and returns `null`. Inline steps share the run's named outputs and append to its trace; if an inline step fails, execution stops and the `branch` step fails with that step's error code and message.

```json
{
  "name": "maybe-open-invoice",
  "type": "branch",
  "payload": {
    "condition": {
      "equals": {
        "left": "{{ inputs.createInvoice }}",
        "right": true
      }
    },
    "then": [
      {
        "name": "open-invoice",
        "type": "mutation",
        "payload": {
          "table": "dues_invoices",
          "action": "insert",
          "values": {
            "tenant_id": "{{ steps.membership.tenant_id }}",
            "member_id": "{{ steps.membership.member_id }}",
            "amount_cents": "{{ inputs.invoiceAmountCents }}",
            "status": "open"
          }
        }
      }
    ],
    "else": []
  }
}
```

### `parallel`

Starts every inline step in `steps` together. Their reads and writes share the run's transaction, so they reach the database one at a time. Each branch receives a copy of the prior named outputs and its own trace buffer; once every branch finishes, branch traces merge into the run's trace in definition order. Named outputs written inside a parallel branch do not propagate to sibling branches or later steps.

If any branch fails, the runner waits for all branches to finish, merges their traces, and fails the `parallel` step with code `step_failed`.

```json
{
  "name": "load-records",
  "type": "parallel",
  "payload": {
    "steps": [
      {
        "name": "event",
        "type": "query",
        "payload": { "table": "events", "id": "{{ inputs.eventId }}", "required": true }
      },
      {
        "name": "member",
        "type": "query",
        "payload": { "table": "members", "id": "{{ inputs.memberId }}", "required": true }
      }
    ]
  },
  "output": "records"
}
```

## Load and run a workflow

`AddBifrostQL` registers `IBifrostWorkflowExecutor`, `IWorkflowDataExecutor`, `IWorkflowRunner`, `WorkflowTriggerHost`, `WorkflowScheduler`, and an empty `IReadOnlyDictionary<string, WorkflowDefinition>` by default. `AddBifrostAppMetadata` loads only `entities`, leaving `workflows` empty on the cached `AppMetadataModel`.

To load workflows from your app-metadata JSON file, register `IReadOnlyDictionary<string, WorkflowDefinition>` after `AddBifrostQL` using `WorkflowConfigCollector.FromJson` (or `WorkflowConfigCollector.FromOverlay` if you already have an `AppMetadataModel`):

```csharp
using BifrostQL.Core.Workflows;

var overlayPath = Path.Combine(
    builder.Environment.ContentRootPath, "app-metadata.json");

builder.Services.AddSingleton<IReadOnlyDictionary<string, WorkflowDefinition>>(_ =>
{
    var json = File.Exists(overlayPath) ? File.ReadAllText(overlayPath) : "{}";
    return WorkflowConfigCollector.FromJson(json);
});
```

`IWorkflowRunner`, `WorkflowTriggerHost`, and `WorkflowScheduler` resolve `IReadOnlyDictionary<string, WorkflowDefinition>` from DI, so that registration enables manual runs, triggers, and scheduled ticks.

To invoke a manual workflow from an ASP.NET endpoint, resolve `IWorkflowRunner`, project the caller's user context with `GetBifrostUserContextAsync`, and inspect the returned `WorkflowRunResult`:

```csharp
using BifrostQL.Core.Workflows;
using BifrostQL.Server;

app.UseAuthorization(); // after app.UseBifrostQL(...), before your routes
app.MapPost("/workflows/record-payment", async (
    RecordPaymentRequest request,
    HttpContext http,
    IWorkflowRunner workflows) =>
{
    IDictionary<string, object?> userContext;
    try
    {
        userContext = await http.GetBifrostUserContextAsync();
    }
    catch (BifrostIdentityRejectedException)
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    var inputs = new Dictionary<string, object?>
    {
        ["invoiceId"] = request.InvoiceId,
        ["amountCents"] = request.AmountCents,
    };

    var result = await workflows.RunAsync(
        "record-payment", inputs, userContext, http.RequestAborted);

    if (result.Succeeded)
        return Results.Ok(new { outputs = result.Outputs, trace = result.Trace });

    return result.Error?.Code switch
    {
        "workflow_not_found" or "not_found" => Results.NotFound(),
        "invalid_input" => Results.BadRequest(result.Error.Message),
        "conflict" => Results.Conflict(result.Error.Message),
        _ => Results.Problem(result.Error?.Message ?? "Workflow step failed."),
    };
}).RequireAuthorization();

record RecordPaymentRequest(int InvoiceId, long AmountCents);
```

`GetBifrostUserContextAsync` returns an empty dictionary for an unauthenticated caller, so gate the route with `RequireAuthorization()` (or an explicit authentication check) when the workflow must require a signed-in user. Register `builder.Services.AddAuthorization();` before `builder.Build()`, and call `app.UseAuthorization();` after `app.UseBifrostQL(...)` and before your routes. Without both lines, `.RequireAuthorization()` answers 500 or 401 even for a signed-in caller.

### Verifying results and error codes

`WorkflowRunResult` exposes:

- `Succeeded`: `true` when every step completed.
- `Outputs`: named outputs from steps that declared `output` (empty dictionary on failure).
- `Trace`: ordered `WorkflowStepTrace` entries (`StepName`, `StepType`, `Succeeded`, `Output`, `Error`) through the last step that ran.
- `Error`: `WorkflowRunError` (`Code`, `Message`, `StepName`) when `Succeeded` is `false`.

| Error code | `Error.Message` | `Error.StepName` | Cause |
|---|---|---|---|
| `workflow_not_found` | `Workflow was not found.` | `null` | `name` is not registered. Passing a null or whitespace name throws `ArgumentException`. |
| `invalid_input` | `Invalid workflow input.` | `null` | A key listed in `inputs.required` is missing or `null`. |
| `not_found` | `Workflow row was not found.` | Failing step | A `query` step with `"required": true` returned no row, an update step with `"required": true` changed none, or a `transition` step found no row or a different state than `from`. |
| `conflict` | `Workflow step failed.` | Failing step | An executor call threw a `BifrostExecutionError` with code `CONFLICT` or a database unique-key violation. |
| `step_failed` | `Workflow step failed.` | Failing step | Any other step failure: missing runtime payload field, unsupported `mutation` action, `"allowed": false` on `policy-check`, invalid `branch` condition, failed `parallel` child step, malformed template, or executor exception. |

When an executor call or template resolution throws, the exception is logged at warning level through the attached `BifrostErrorSink` logger, while the run's trace carries only the fixed step error message. Only `OperationCanceledException` propagates out of `RunAsync`. Every other exception, including an `ArgumentException` from the executor (for example a `mutation` step whose `values` names a column the table does not have, or a `transition` on a table without a single-column primary key), ends the run with `step_failed`.

## Triggers

Workflows support four trigger types. Non-manual triggers configure their matching keys inside a `payload` object:

- `manual`: called explicitly by application code or an HTTP shim.

```json
{ "type": "manual" }
```

- `on-mutation`: runs after a matching generated mutation succeeds. `payload.action` matches `"insert"`, `"update"`, or `"delete"` (case-insensitive).

```json
{
  "type": "on-mutation",
  "payload": {
    "table": "public.members",
    "action": "insert"
  }
}
```

- `on-state-transition`: runs after a matching state-machine transition succeeds. `payload.from` and `payload.to` match case-insensitively.

```json
{
  "type": "on-state-transition",
  "payload": {
    "table": "public.members",
    "from": "pending",
    "to": "active"
  }
}
```

- `scheduled`: runs from `WorkflowScheduler.TickAsync` when `payload.runOnTick` is `true` or `payload.intervalSeconds` is a positive integer. BifrostQL does not call `TickAsync` on a timer: your host calls it. A `runOnTick` workflow runs on every call. An `intervalSeconds` workflow runs on its first call and then on the first call at least `intervalSeconds` after its last run started; a call inside the interval skips it. The last-run times are kept in memory by the `WorkflowScheduler` instance, so a restart runs every interval workflow on its first tick again.

```json
{
  "type": "scheduled",
  "payload": {
    "runOnTick": true
  }
}
```

The `table` of an `on-mutation` or `on-state-transition` trigger names one table. Write it schema-qualified (`"table": "public.members"`) to match exactly that table. A bare name (`"table": "members"`) matches only while it is unique in the model. If two schemas define it, that workflow matches neither table instead of firing for both: BifrostQL logs one warning naming the workflow per loaded model and skips it on every write, while every other workflow the write matches still runs. Nothing checks this at startup, so qualify the name on any database with more than one schema.

Trigger inputs:

| Trigger | Input | Value |
|---|---|---|
| `on-mutation` | `table` | Schema-qualified table, e.g. `public.members` |
| `on-mutation` | `action`, `result`, `data` | `insert`, `update` or `delete`; the mutation result; the written data |
| `on-state-transition` | `entity` | Schema-qualified table, e.g. `public.members` |
| `on-state-transition` | `entityKey` | The row's full primary key, column name to value (`{ "member_id": 7 }`; every column of a composite key) |
| `on-state-transition` | `from`, `to`, `actor`, `eventName` | The transition |
| `scheduled` | `scheduledAt` | ISO 8601 timestamp passed to `WorkflowScheduler.TickAsync` |

Read a key component in a step template as `{{ inputs.entityKey.member_id }}`.

Non-manual triggers set an internal suppression flag while running so workflow-generated mutations do not recursively trigger more workflows.

A run started inside an HTTP request uses that request's GraphQL endpoint. A run started without one, from a hosted service or a timer, uses the only registered endpoint. When the host registers several, name the one those runs use, or they fail with `step_failed` and write nothing:

```json
{ "Workflows": { "Endpoint": "/graphql/sales" } }
```

The built-in scheduler (`WorkflowScheduler.TickAsync`) is in-process and single-instance. Use it for local automation and samples. For durable or multi-instance scheduling, invoke `IWorkflowRunner.RunAsync` from an external job runner.

## Execution and cancellation

`IWorkflowRunner.RunAsync` and every `IWorkflowDataExecutor` method (`QuerySingleAsync`, `InsertAsync`, `UpdateAsync`, `TransitionAsync`) accept an optional `CancellationToken`. Cancelling the token stops the run with `OperationCanceledException` rather than reporting a failed step. Pass `HttpContext.RequestAborted` from a manual HTTP endpoint so a client disconnect stops the run and cancels its queries and mutations.

`WorkflowScheduler.TickAsync` forwards its `CancellationToken` to scheduled runs. Runs started by `on-mutation` and `on-state-transition` triggers pass `CancellationToken.None` and are not cancellable. Custom `IWorkflowDataExecutor` implementations accept an optional `CancellationToken` on every method.

The executor resolves tables against the same endpoint the GraphQL pipeline picks for the current request. On a host with more than one endpoint, a request whose path matches none of them is refused instead of falling back to the first endpoint.

## Related

- [Workflow Mutations and Audit Trail](/BifrostQL/guides/workflow-mutations/) — sidecar C# workflow endpoints, `IBifrostWorkflowExecutor`, and the `audit_log` table convention.
- [Server Operations](/BifrostQL/guides/server-operations/) — application-defined GraphQL fields that execute multiple reads and writes in a single transaction.
- [Metadata-Defined State Machines](/BifrostQL/guides/state-machines/) — lifecycle rules enforced by `transition` steps and events that fire `on-state-transition` triggers.
- [App Metadata Overlay](/BifrostQL/concepts/app-metadata-overlay/) — the standalone JSON file format that holds `entities` and `workflows`.
- [Authorization Policies](/BifrostQL/guides/authorization/) — table and column policies enforced on data steps and checked pre-flight via `IPolicyGateAccessor`.
