using System.Text.Json;
using BifrostQL.Core.Resolvers;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Core.Workflows;

/// <summary>
/// Runs a workflow's steps in order through <see cref="IWorkflowDataExecutor"/>. A step failure
/// returns a failed <see cref="WorkflowRunResult"/>; cancelling <c>cancellationToken</c> stops the
/// run with <see cref="OperationCanceledException"/>, never a step failure. When the executor is an
/// <see cref="ITransactionalWorkflowExecutor"/> (BifrostQL's own is), the steps run in one
/// transaction: a failed or cancelled run leaves nothing written, including the steps its trace
/// reports as succeeded.
/// </summary>
public interface IWorkflowRunner
{
    Task<WorkflowRunResult> RunAsync(
        string name,
        IDictionary<string, object?> inputs,
        IDictionary<string, object?> userContext,
        CancellationToken cancellationToken = default);

    Task<WorkflowRunResult> RunAsync(
        WorkflowDefinition workflow,
        IDictionary<string, object?> inputs,
        IDictionary<string, object?> userContext,
        CancellationToken cancellationToken = default);
}

public sealed record WorkflowRunResult(
    bool Succeeded,
    IReadOnlyDictionary<string, object?> Outputs,
    IReadOnlyList<WorkflowStepTrace> Trace,
    WorkflowRunError? Error = null);

public sealed record WorkflowStepTrace(
    string StepName,
    string StepType,
    bool Succeeded,
    object? Output = null,
    string? Error = null);

public sealed record WorkflowRunError(
    string Code,
    string Message,
    string? StepName = null);

public sealed class WorkflowRunner : IWorkflowRunner
{
    private const string InputError = "Invalid workflow input.";
    private const string StepError = "Workflow step failed.";
    private const string NotRunError = "Workflow step did not run, because another step failed.";

    private readonly IReadOnlyDictionary<string, WorkflowDefinition> _workflows;
    private readonly IWorkflowDataExecutor _executor;

    public WorkflowRunner(
        IReadOnlyDictionary<string, WorkflowDefinition> workflows,
        IWorkflowDataExecutor executor)
    {
        _workflows = workflows ?? throw new ArgumentNullException(nameof(workflows));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    public Task<WorkflowRunResult> RunAsync(
        string name,
        IDictionary<string, object?> inputs,
        IDictionary<string, object?> userContext,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Workflow name is required.", nameof(name));

        if (!_workflows.TryGetValue(name, out var workflow))
        {
            return Task.FromResult(Failed(
                "workflow_not_found",
                "Workflow was not found.",
                Array.Empty<WorkflowStepTrace>()));
        }

        return RunAsync(workflow, inputs, userContext, cancellationToken);
    }

    public async Task<WorkflowRunResult> RunAsync(
        WorkflowDefinition workflow,
        IDictionary<string, object?> inputs,
        IDictionary<string, object?> userContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(userContext);

        var inputError = ValidateInputs(workflow, inputs);
        if (inputError is not null)
            return Failed("invalid_input", inputError, Array.Empty<WorkflowStepTrace>());

        if (_executor is not ITransactionalWorkflowExecutor transactional)
            return await RunStepsAsync(workflow, inputs, userContext, _executor, cancellationToken);

        WorkflowRunResult? result = null;
        var opened = false;
        try
        {
            return await transactional.RunInTransactionAsync(async transaction =>
            {
                opened = true;
                result = await RunStepsAsync(workflow, inputs, userContext, transaction, cancellationToken);
                return result.Succeeded ? result : throw new RollBackException();
            }, cancellationToken);
        }
        catch (RollBackException)
        {
            return result!;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && (!opened || result is { Succeeded: true }))
        {
            // No step failed: the transaction could not be opened (no database, no endpoint), or every
            // step succeeded and the commit did not (a deferred constraint, a lost connection).
            var code = IsConflict(ex) ? "conflict" : "step_failed";
            BifrostErrorSink.Logger?.LogWarning(
                ex, "Workflow '{WorkflowName}' could not {Phase} its transaction, code {Code}.", workflow.Name, opened ? "commit" : "open", code);
            return Failed(code,
                opened ? "Workflow could not be committed." : "Workflow could not be started.",
                result?.Trace ?? Array.Empty<WorkflowStepTrace>());
        }
    }

    private async Task<WorkflowRunResult> RunStepsAsync(
        WorkflowDefinition workflow,
        IDictionary<string, object?> inputs,
        IDictionary<string, object?> userContext,
        IWorkflowDataExecutor executor,
        CancellationToken cancellationToken)
    {
        var trace = new List<WorkflowStepTrace>();
        var context = new WorkflowExecutionContext(executor, inputs, userContext, trace, cancellationToken);

        var outcome = await ExecuteStepsAsync(workflow.Steps, context);
        if (!outcome.Succeeded)
        {
            var failure = outcome.FailedResult!;
            return Failed(
                failure.ErrorCode ?? "step_failed",
                failure.Trace.Error ?? StepError,
                trace,
                outcome.FailedStep!.Name);
        }

        return new WorkflowRunResult(true, new Dictionary<string, object?>(context.NamedOutputs), trace);
    }

    /// <summary>
    /// Runs a sequence of steps in order: executes each, appends its trace, and stashes
    /// any named output. Stops at the first failed step. The two callers differ only in
    /// how they react to a failure — <see cref="RunAsync(WorkflowDefinition, IDictionary{string, object?}, IDictionary{string, object?}, CancellationToken)"/>
    /// returns a failed <see cref="WorkflowRunResult"/>; <see cref="RunInlineStepsAsync"/>
    /// throws — so that decision stays with the caller via the returned outcome.
    /// </summary>
    private async Task<StepSequenceOutcome> ExecuteStepsAsync(
        IEnumerable<WorkflowStep> steps,
        WorkflowExecutionContext context)
    {
        object? last = null;
        foreach (var step in steps)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var result = await RunStepAsync(step, context);
            context.Trace.Add(result.Trace);
            if (!result.Succeeded)
                return new StepSequenceOutcome(false, step, result, last);

            last = result.Output;
            if (!string.IsNullOrWhiteSpace(step.Output))
                context.NamedOutputs[step.Output] = result.Output;
        }

        return new StepSequenceOutcome(true, null, null, last);
    }

    private async Task<StepRunResult> RunStepAsync(
        WorkflowStep step,
        WorkflowExecutionContext context)
    {
        try
        {
            var output = ParseStepKind(step.Type) switch
            {
                WorkflowStepKind.Query => await RunQueryAsync(step, context),
                WorkflowStepKind.Mutation => await RunMutationAsync(step, context),
                WorkflowStepKind.Transition => await RunTransitionAsync(step, context),
                WorkflowStepKind.PolicyCheck => RunPolicyCheck(step),
                WorkflowStepKind.Audit => await RunAuditAsync(step, context),
                WorkflowStepKind.Branch => await RunBranchAsync(step, context),
                WorkflowStepKind.Parallel => await RunParallelAsync(step, context),
                _ => throw new WorkflowStepException("step_failed", StepError),
            };

            return StepRunResult.Success(new WorkflowStepTrace(step.Name, step.Type, true, output), output);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            // The caller went away: stop the run rather than record a failed step and
            // carry on to the next one.
            throw;
        }
        catch (WorkflowStepException ex)
        {
            return StepRunResult.Failure(
                new WorkflowStepTrace(step.Name, step.Type, false, Error: ex.Message),
                ex.Code);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An ArgumentException from the executor (a `values` column the table does not
            // have, a transition on a table without a single-column key) is a step failure like
            // any other. It used to escape RunAsync and, from a trigger, the write's observer
            // notification.
            // Classify server-side against the full exception chain: the CONFLICT
            // error, or the raw driver error with its duplicate-key code, lives on
            // the InnerException because the client-facing message is sanitized.
            // Cancellation is not a step failure: it propagates and stops the run.
            var code = IsConflict(ex) ? "conflict" : "step_failed";
            // The trace carries only the fixed step error, so the detail goes to the log.
            BifrostErrorSink.Logger?.LogWarning(ex,
                "Workflow step '{StepName}' ({StepType}) failed as {Code}.", step.Name, step.Type, code);
            return StepRunResult.Failure(
                new WorkflowStepTrace(step.Name, step.Type, false, Error: WasTurnedAway(ex) ? NotRunError : StepError),
                code);
        }
    }

    // A sibling of a `parallel` step whose failure had already ended the run's transaction.
    private static bool WasTurnedAway(Exception? ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            if (OperationWriteScope.WasTurnedAway(current))
                return true;
        }
        return false;
    }

    private static bool IsConflict(Exception? ex)
    {
        // A conflict is read from a code: the CONFLICT error BifrostQL raised, or a
        // driver's duplicate-key code. Never from message text, which can quote the
        // caller's values, BifrostQL's own conflict message included.
        for (var current = ex; current != null; current = current.InnerException)
        {
            if (current is BifrostExecutionError { ErrorCode: BifrostExecutionError.ConflictCode })
                return true;
        }
        return BifrostExecutionError.IsUniqueViolation(ex);
    }

    // The step-kind vocabulary. The accepted Type string values are wire/config
    // contract, so ParseStepKind keeps them verbatim while lifting dispatch off the
    // raw string literal. An unrecognized Type fails the step exactly as before.
    private enum WorkflowStepKind
    {
        Query,
        Mutation,
        Transition,
        PolicyCheck,
        Audit,
        Branch,
        Parallel,
    }

    private static WorkflowStepKind ParseStepKind(string type)
        => type.ToLowerInvariant() switch
        {
            "query" => WorkflowStepKind.Query,
            "mutation" => WorkflowStepKind.Mutation,
            "transition" => WorkflowStepKind.Transition,
            "policy-check" => WorkflowStepKind.PolicyCheck,
            "audit" => WorkflowStepKind.Audit,
            "branch" => WorkflowStepKind.Branch,
            "parallel" => WorkflowStepKind.Parallel,
            _ => throw new WorkflowStepException("step_failed", StepError),
        };

    private async Task<object?> RunQueryAsync(WorkflowStep step, WorkflowExecutionContext context)
    {
        var payload = RequirePayload(step);
        var table = RequiredString(payload, "table");
        var id = ResolveValue(RequiredProperty(payload, "id"), context)
            ?? throw new WorkflowStepException("step_failed", StepError);
        var row = await context.Executor.QuerySingleAsync(table, id, context.UserContext, context.CancellationToken);
        if (row is null && RequiresRow(payload))
            throw new WorkflowStepException("not_found", "Workflow row was not found.");
        return row;
    }

    private static bool RequiresRow(JsonElement payload)
        => payload.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.True;

    private async Task<object?> RunMutationAsync(WorkflowStep step, WorkflowExecutionContext context)
    {
        var payload = RequirePayload(step);
        var table = RequiredString(payload, "table");
        var action = OptionalString(payload, "action") ?? "update";
        var values = ResolveObject(RequiredProperty(payload, "values"), context);

        if (string.Equals(action, "insert", StringComparison.OrdinalIgnoreCase))
        {
            var key = new WorkflowInsertedKey();
            var keyedContext = Auth.UserContexts.Copy(context.UserContext);
            keyedContext[WorkflowInsertedKey.ContextKey] = key;
            await context.Executor.InsertAsync(table, values, keyedContext, context.CancellationToken);
            // A later step refers to the row by the key it got. What the step sent stays as sent.
            foreach (var (field, value) in key.Fields)
            {
                if (!values.TryGetValue(field, out var sent) || sent is null)
                    values[field] = value;
            }
        }
        else if (string.Equals(action, "update", StringComparison.OrdinalIgnoreCase))
        {
            // An update that finds no row passes unless the step requires it: running workflows rely on that.
            var affectedRows = await context.Executor.UpdateAsync(table, values, context.UserContext, context.CancellationToken);
            if (affectedRows == 0 && RequiresRow(payload))
                throw new WorkflowStepException("not_found", "Workflow row was not found.");
        }
        else
            throw new WorkflowStepException("step_failed", StepError);

        return values;
    }

    private async Task<object?> RunTransitionAsync(WorkflowStep step, WorkflowExecutionContext context)
    {
        var payload = RequirePayload(step);
        var table = RequiredString(payload, "table");
        var id = ResolveValue(RequiredProperty(payload, "id"), context)
            ?? throw new WorkflowStepException("step_failed", StepError);
        var stateColumn = RequiredString(payload, "stateColumn");
        var from = RequiredString(payload, "from");
        var to = RequiredString(payload, "to");

        var row = await context.Executor.QuerySingleAsync(table, id, context.UserContext, context.CancellationToken);
        if (row is null
            || !row.TryGetValue(stateColumn, out var current)
            || !string.Equals(current?.ToString(), from, StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkflowStepException("not_found", "Workflow row was not found.");
        }

        // The write carries only the key and the state, and lands only while the row still holds
        // the state read above. Echoing the whole row back failed on any column the update input
        // leaves out (computed, blind-index), overwrote concurrent edits to other columns, and let
        // a concurrent transition between this read and the write go unseen.
        await context.Executor.TransitionAsync(
            new WorkflowTransition(table, id, stateColumn, Convert.ToString(current, System.Globalization.CultureInfo.InvariantCulture)!, to),
            context.UserContext, context.CancellationToken);
        return new Dictionary<string, object?>(row, StringComparer.OrdinalIgnoreCase)
        {
            [stateColumn] = to,
        };
    }

    private static object RunPolicyCheck(WorkflowStep step)
    {
        var payload = RequirePayload(step);
        if (payload.TryGetProperty("allowed", out var allowed)
            && allowed.ValueKind == JsonValueKind.False)
        {
            throw new WorkflowStepException("step_failed", StepError);
        }

        _ = RequiredString(payload, "table");
        _ = RequiredString(payload, "action");
        return true;
    }

    private async Task<object?> RunAuditAsync(WorkflowStep step, WorkflowExecutionContext context)
    {
        var payload = RequirePayload(step);
        var values = new Dictionary<string, object?>
        {
            ["action"] = ResolveValue(RequiredProperty(payload, "action"), context),
            ["entity_type"] = ResolveValue(RequiredProperty(payload, "entityType"), context),
            ["entity_id"] = ResolveValue(RequiredProperty(payload, "entityId"), context)?.ToString(),
        };

        if (payload.TryGetProperty("summary", out var summary))
            values["summary"] = ResolveValue(summary, context);
        if (payload.TryGetProperty("tenantId", out var tenantId))
            values["tenant_id"] = ResolveValue(tenantId, context);
        if (payload.TryGetProperty("actorUserId", out var actorUserId))
            values["actor_user_id"] = ResolveValue(actorUserId, context);
        if (payload.TryGetProperty("createdAt", out var createdAt))
            values["created_at"] = ResolveValue(createdAt, context);

        // The audit row is the engine's bookkeeping, written as the engine (the same identity the
        // state-transition audit observer uses), so `audit_log { policy-actions: read }` keeps
        // clients out of the table without blocking the workflow's own audit step. The copy keeps
        // the caller's tenant, so the tenant filter still pins the row to the caller's tenant.
        var auditContext = Auth.UserContexts.Copy(context.UserContext);
        auditContext[Auth.PolicyIdentity.EngineContextKey] = Auth.PolicyIdentity.EngineMarker;
        await context.Executor.InsertAsync("audit_log", values, auditContext, context.CancellationToken);
        return values;
    }

    private async Task<object?> RunBranchAsync(WorkflowStep step, WorkflowExecutionContext context)
    {
        var payload = RequirePayload(step);
        var branch = EvaluateCondition(RequiredProperty(payload, "condition"), context)
            ? "then"
            : "else";

        if (!payload.TryGetProperty(branch, out var steps) || steps.ValueKind != JsonValueKind.Array)
            return null;

        return await RunInlineStepsAsync(steps, context);
    }

    private async Task<object?> RunParallelAsync(WorkflowStep step, WorkflowExecutionContext context)
    {
        var payload = RequirePayload(step);
        var steps = RequiredProperty(payload, "steps");
        if (steps.ValueKind != JsonValueKind.Array)
            throw new WorkflowStepException("step_failed", StepError);

        var inlineSteps = DeserializeSteps(steps);
        // Each branch gets its OWN trace buffer, never the shared context.Trace: a branch whose
        // step is itself composite (branch/foreach/parallel) appends to its context's Trace from a
        // Task.WhenAll continuation, so sharing one List across concurrent branches is a data race
        // (List.Add is not thread-safe — torn Count, lost entries, or an IndexOutOfRange during a
        // resize that can crash the run). Buffers merge into context.Trace AFTER the barrier, in
        // branch order, so the recorded trace is both race-free and deterministic.
        var branches = inlineSteps.Select(s =>
        {
            var branchTrace = new List<WorkflowStepTrace>();
            var isolated = new WorkflowExecutionContext(context.Executor, context.Inputs, context.UserContext, branchTrace, context.CancellationToken);
            foreach (var (key, value) in context.NamedOutputs)
                isolated.NamedOutputs[key] = value;
            return (task: RunStepAsync(s, isolated), trace: branchTrace);
        }).ToArray();

        var results = await Task.WhenAll(branches.Select(b => b.task));
        foreach (var (branch, result) in branches.Zip(results))
        {
            // A composite step's own entry follows its inner steps', as in a sequence.
            context.Trace.AddRange(branch.trace);
            context.Trace.Add(result.Trace);
        }

        if (results.Any(r => !r.Succeeded))
            throw new WorkflowStepException("step_failed", StepError);

        return results.Select(r => r.Output).ToArray();
    }

    private async Task<object?> RunInlineStepsAsync(JsonElement steps, WorkflowExecutionContext context)
    {
        var outcome = await ExecuteStepsAsync(DeserializeSteps(steps), context);
        if (!outcome.Succeeded)
        {
            var failure = outcome.FailedResult!;
            throw new WorkflowStepException(failure.ErrorCode ?? "step_failed", failure.Trace.Error ?? StepError);
        }

        return outcome.LastOutput;
    }

    private static IReadOnlyList<WorkflowStep> DeserializeSteps(JsonElement steps)
        => JsonSerializer.Deserialize<IReadOnlyList<WorkflowStep>>(
               steps.GetRawText(),
               WorkflowJson.Options)
           ?? Array.Empty<WorkflowStep>();

    private static JsonElement RequirePayload(WorkflowStep step)
    {
        if (step.Payload is null || step.Payload.Value.ValueKind != JsonValueKind.Object)
            throw new WorkflowStepException("step_failed", StepError);
        return step.Payload.Value;
    }

    private static JsonElement RequiredProperty(JsonElement payload, string name)
    {
        if (!payload.TryGetProperty(name, out var value)
            || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            throw new WorkflowStepException("step_failed", StepError);
        }

        return value;
    }

    private static string RequiredString(JsonElement payload, string name)
        => ResolveLiteralString(RequiredProperty(payload, name))
           ?? throw new WorkflowStepException("step_failed", StepError);

    private static string? OptionalString(JsonElement payload, string name)
        => payload.TryGetProperty(name, out var value) ? ResolveLiteralString(value) : null;

    private static string? ResolveLiteralString(JsonElement value)
        => value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();

    private static Dictionary<string, object?> ResolveObject(
        JsonElement value,
        WorkflowExecutionContext context)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new WorkflowStepException("step_failed", StepError);

        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in value.EnumerateObject())
            result[property.Name] = ResolveValue(property.Value, context);
        return result;
    }

    private static object? ResolveValue(JsonElement value, WorkflowExecutionContext context)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => ResolveTemplate(value.GetString()!, context),
            JsonValueKind.Number when value.TryGetInt64(out var l) => l,
            JsonValueKind.Number when value.TryGetDouble(out var d) => d,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            JsonValueKind.Object => ResolveObject(value, context),
            JsonValueKind.Array => value.EnumerateArray().Select(v => ResolveValue(v, context)).ToArray(),
            _ => value.ToString(),
        };
    }

    private static object? ResolveTemplate(string value, WorkflowExecutionContext context)
    {
        var trimmed = value.Trim();
        if (!trimmed.StartsWith("{{", StringComparison.Ordinal) || !trimmed.EndsWith("}}", StringComparison.Ordinal))
            return value;

        var path = trimmed[2..^2].Trim();
        var parts = path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // A malformed template (e.g. "{{ inputs }}") or an unknown root (a typo like
        // "{{ input.x }}") must fail rather than be written verbatim into a mutation
        // or state-transition payload — a silent "{{ ... }}" literal in the database
        // is a data-integrity hazard, not a valid default.
        if (parts.Length < 2)
            throw new BifrostExecutionError(
                $"Malformed workflow template '{value}'; expected '{{{{ inputs.<name> }}}}' or '{{{{ steps.<step>.<name> }}}}'.");

        if (string.Equals(parts[0], "inputs", StringComparison.OrdinalIgnoreCase))
            return ResolvePath(context.Inputs, parts.Skip(1));

        if (string.Equals(parts[0], "steps", StringComparison.OrdinalIgnoreCase))
        {
            // A missing step output is legitimately null (the step may not have run,
            // e.g. a skipped conditional branch); only the structural cases throw.
            if (!context.NamedOutputs.TryGetValue(parts[1], out var stepOutput))
                return null;
            return ResolvePath(stepOutput, parts.Skip(2));
        }

        throw new BifrostExecutionError(
            $"Unknown workflow template root '{parts[0]}' in '{value}'; expected 'inputs' or 'steps'.");
    }

    private static object? ResolvePath(object? value, IEnumerable<string> path)
    {
        var current = value;
        foreach (var segment in path)
        {
            if (current is IDictionary<string, object?> dictionary)
            {
                current = dictionary.TryGetValue(segment, out var next) ? next : null;
                continue;
            }

            return null;
        }

        return current;
    }

    private static bool EvaluateCondition(JsonElement condition, WorkflowExecutionContext context)
    {
        if (condition.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return condition.GetBoolean();

        if (condition.ValueKind != JsonValueKind.Object
            || !condition.TryGetProperty("equals", out var equals)
            || equals.ValueKind != JsonValueKind.Object)
        {
            throw new WorkflowStepException("step_failed", StepError);
        }

        var left = ResolveValue(RequiredProperty(equals, "left"), context);
        var right = ResolveValue(RequiredProperty(equals, "right"), context);
        return Equals(left?.ToString(), right?.ToString());
    }

    private static string? ValidateInputs(
        WorkflowDefinition workflow,
        IDictionary<string, object?> inputs)
    {
        if (workflow.Inputs is null
            || workflow.Inputs.Value.ValueKind != JsonValueKind.Object
            || !workflow.Inputs.Value.TryGetProperty("required", out var required)
            || required.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var item in required.EnumerateArray())
        {
            var key = item.GetString();
            if (string.IsNullOrWhiteSpace(key)
                || !inputs.TryGetValue(key, out var value)
                || value is null)
            {
                return InputError;
            }
        }

        return null;
    }

    private static WorkflowRunResult Failed(
        string code,
        string message,
        IReadOnlyList<WorkflowStepTrace> trace,
        string? stepName = null)
        => new(false, new Dictionary<string, object?>(), trace, new WorkflowRunError(code, message, stepName));

    private sealed class WorkflowExecutionContext
    {
        public WorkflowExecutionContext(
            IWorkflowDataExecutor executor,
            IDictionary<string, object?> inputs,
            IDictionary<string, object?> userContext,
            List<WorkflowStepTrace> trace,
            CancellationToken cancellationToken)
        {
            Executor = executor;
            Inputs = inputs;
            UserContext = userContext;
            Trace = trace;
            CancellationToken = cancellationToken;
        }

        public CancellationToken CancellationToken { get; }

        /// <summary>The run's data access: its transaction, or the runner's executor when it has none.</summary>
        public IWorkflowDataExecutor Executor { get; }

        public IDictionary<string, object?> Inputs { get; }
        public IDictionary<string, object?> UserContext { get; }
        public Dictionary<string, object?> NamedOutputs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<WorkflowStepTrace> Trace { get; }
    }

    private sealed record StepRunResult(bool Succeeded, WorkflowStepTrace Trace, object? Output, string? ErrorCode = null)
    {
        public static StepRunResult Success(WorkflowStepTrace trace, object? output)
            => new(true, trace, output);

        public static StepRunResult Failure(WorkflowStepTrace trace, string errorCode)
            => new(false, trace, null, errorCode);
    }

    // Result of running a step sequence: whether every step succeeded, the failing step
    // and its result when one failed, and the last step's output. Lets RunAsync and
    // RunInlineStepsAsync share the loop while keeping their own failure reaction.
    private sealed record StepSequenceOutcome(
        bool Succeeded,
        WorkflowStep? FailedStep,
        StepRunResult? FailedResult,
        object? LastOutput);

    /// <summary>Leaves the transaction body of a failed run, so the transaction rolls back.</summary>
    private sealed class RollBackException : Exception;

    private sealed class WorkflowStepException : Exception
    {
        public WorkflowStepException(string code, string message)
            : base(message)
        {
            Code = code;
        }

        public string Code { get; }
    }
}
