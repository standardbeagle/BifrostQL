using System.Text.Json;
using BifrostQL.Core.Workflows;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test;

public class WorkflowRunnerTests
{
    private static WorkflowDefinition QueryThenAudit() => new()
    {
        Name = "cancel-me",
        Trigger = new WorkflowTrigger { Type = "manual" },
        Inputs = Json("""{ "type": "object" }"""),
        Steps = new[]
        {
            new WorkflowStep { Name = "load", Type = "query", Payload = Json("""{ "table": "members", "id": "1" }""") },
            new WorkflowStep { Name = "audit", Type = "audit", Payload = Json("""{ "action": "x", "entityType": "members", "entityId": "1" }""") },
        },
    };

    [Fact]
    public async Task RunAsync_PassesTheCallersTokenToEveryExecutorCall()
    {
        var executor = new CapturingWorkflowDataExecutor();
        var runner = new WorkflowRunner(new Dictionary<string, WorkflowDefinition>(), executor);
        using var cts = new CancellationTokenSource();

        var result = await runner.RunAsync(QueryThenAudit(), new Dictionary<string, object?>(),
            new Dictionary<string, object?>(), cts.Token);

        result.Succeeded.Should().BeTrue();
        executor.Tokens.Should().HaveCount(2).And.OnlyContain(t => t == cts.Token,
            "a client disconnect must reach the pipeline's queries and mutations");
    }

    [Fact]
    public async Task RunAsync_ACanceledCaller_StopsTheRun_InsteadOfRunningTheNextStep()
    {
        var executor = new CapturingWorkflowDataExecutor();
        var runner = new WorkflowRunner(new Dictionary<string, WorkflowDefinition>(), executor);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var run = () => runner.RunAsync(QueryThenAudit(), new Dictionary<string, object?>(),
            new Dictionary<string, object?>(), cts.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        executor.Inserts.Should().BeEmpty("the audit step after the canceled query never runs");
    }

    [Fact]
    public async Task RunAsync_ExecutesQueryMutationTransitionPolicyAuditBranchAndParallelStepsThroughExecutor()
    {
        var executor = new CapturingWorkflowDataExecutor();
        executor.Rows[("members", "1")] = new Dictionary<string, object?>
        {
            ["member_id"] = 1L,
            ["status"] = "pending",
            ["first_name"] = "Ada",
        };

        var workflow = new WorkflowDefinition
        {
            Name = "member-lifecycle",
            Trigger = new WorkflowTrigger { Type = "manual" },
            Inputs = Json("""{ "type": "object", "required": [ "memberId" ] }"""),
            Steps = new[]
            {
                new WorkflowStep
                {
                    Name = "load",
                    Type = "query",
                    Payload = Json("""{ "table": "members", "id": "{{ inputs.memberId }}" }"""),
                    Output = "member",
                },
                new WorkflowStep
                {
                    Name = "policy",
                    Type = "policy-check",
                    Payload = Json("""{ "table": "members", "action": "update" }"""),
                },
                new WorkflowStep
                {
                    Name = "rename",
                    Type = "mutation",
                    Payload = Json("""{ "table": "members", "action": "update", "values": { "member_id": "{{ inputs.memberId }}", "first_name": "Augusta", "status": "{{ steps.member.status }}" } }"""),
                    Output = "renameValues",
                },
                new WorkflowStep
                {
                    Name = "activate",
                    Type = "transition",
                    Payload = Json("""{ "table": "members", "id": "{{ inputs.memberId }}", "stateColumn": "status", "from": "pending", "to": "active" }"""),
                    Output = "activated",
                },
                new WorkflowStep
                {
                    Name = "branch",
                    Type = "branch",
                    Payload = Json("""{ "condition": { "equals": { "left": "{{ inputs.audit }}", "right": true } }, "then": [ { "name": "audit-branch", "type": "audit", "payload": { "action": "member.activated", "entityType": "members", "entityId": "{{ inputs.memberId }}" }, "output": "audit" } ] }"""),
                },
                new WorkflowStep
                {
                    Name = "parallel",
                    Type = "parallel",
                    Payload = Json("""{ "steps": [ { "name": "parallel-query", "type": "query", "payload": { "table": "members", "id": "{{ inputs.memberId }}" } } ] }"""),
                },
            },
        };
        var runner = new WorkflowRunner(
            new Dictionary<string, WorkflowDefinition> { [workflow.Name] = workflow },
            executor);

        var result = await runner.RunAsync(
            "member-lifecycle",
            new Dictionary<string, object?> { ["memberId"] = 1L, ["audit"] = true },
            new Dictionary<string, object?> { ["tenant_id"] = 1L });

        result.Succeeded.Should().BeTrue();
        result.Error.Should().BeNull();
        result.Trace.Should().Contain(t => t.StepName == "load" && t.Succeeded);
        result.Trace.Should().Contain(t => t.StepName == "audit-branch" && t.Succeeded);
        executor.Queries.Should().HaveCount(3, "load, transition pre-read, and parallel query all go through the executor");
        executor.Updates.Should().ContainSingle("only the mutation step is a plain update");
        executor.Transitions.Should().ContainSingle().Which.Should().Be(
            new WorkflowTransition("members", 1L, "status", "pending", "active"),
            "the transition writes through the guarded transition seam with the state it read");
        executor.Inserts.Should().ContainSingle(i => i.Table == "audit_log");
        result.Outputs.Should().ContainKey("activated");
    }

    [Fact]
    public async Task RunAsync_BadInputReturnsTypedErrorBeforeAnyStepRuns()
    {
        var executor = new CapturingWorkflowDataExecutor();
        var workflow = new WorkflowDefinition
        {
            Name = "requires-member",
            Trigger = new WorkflowTrigger { Type = "manual" },
            Inputs = Json("""{ "type": "object", "required": [ "memberId" ] }"""),
            Steps = new[]
            {
                new WorkflowStep
                {
                    Name = "load",
                    Type = "query",
                    Payload = Json("""{ "table": "members", "id": "{{ inputs.memberId }}" }"""),
                },
            },
        };

        var result = await new WorkflowRunner(
                new Dictionary<string, WorkflowDefinition> { [workflow.Name] = workflow },
                executor)
            .RunAsync("requires-member", new Dictionary<string, object?>(), new Dictionary<string, object?>());

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be(new WorkflowRunError("invalid_input", "Invalid workflow input."));
        result.Trace.Should().BeEmpty();
        executor.Queries.Should().BeEmpty();
    }

    [Theory]
    // Unknown root ("input" vs "inputs") and a malformed one-part template must
    // abort the step rather than write the literal "{{ ... }}" text into the DB.
    [InlineData("""{ "table": "members", "id": "{{ input.memberId }}" }""")]
    [InlineData("""{ "table": "members", "id": "{{ inputs }}" }""")]
    public async Task RunAsync_MalformedTemplate_FailsStepInsteadOfWritingLiteral(string payload)
    {
        var executor = new CapturingWorkflowDataExecutor();
        var workflow = new WorkflowDefinition
        {
            Name = "bad-template",
            Trigger = new WorkflowTrigger { Type = "manual" },
            Steps = new[]
            {
                new WorkflowStep
                {
                    Name = "load",
                    Type = "query",
                    Payload = Json(payload),
                },
            },
        };

        var result = await new WorkflowRunner(
                new Dictionary<string, WorkflowDefinition> { [workflow.Name] = workflow },
                executor)
            .RunAsync("bad-template", new Dictionary<string, object?> { ["memberId"] = 1L },
                new Dictionary<string, object?>());

        result.Succeeded.Should().BeFalse();
        result.Trace.Should().Contain(t => t.StepName == "load" && !t.Succeeded);
    }

    [Fact]
    public async Task RunAsync_StepFailureAbortsAndSurfacesTypedError()
    {
        var executor = new CapturingWorkflowDataExecutor { FailQueries = true };
        var workflow = new WorkflowDefinition
        {
            Name = "failing",
            Trigger = new WorkflowTrigger { Type = "manual" },
            Steps = new[]
            {
                new WorkflowStep
                {
                    Name = "load",
                    Type = "query",
                    Payload = Json("""{ "table": "members", "id": 1 }"""),
                },
                new WorkflowStep
                {
                    Name = "never-runs",
                    Type = "audit",
                    Payload = Json("""{ "action": "x", "entityType": "members", "entityId": "1" }"""),
                },
            },
        };

        var result = await new WorkflowRunner(
                new Dictionary<string, WorkflowDefinition> { [workflow.Name] = workflow },
                executor)
            .RunAsync("failing", new Dictionary<string, object?>(), new Dictionary<string, object?>());

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be(new WorkflowRunError("step_failed", "Workflow step failed.", "load"));
        result.Trace.Should().ContainSingle().Which.StepName.Should().Be("load");
        executor.Inserts.Should().BeEmpty();
    }

    [Fact]
    public async Task RunAsync_CrossTenantInvisibleQueryReturnsNullThroughExecutor()
    {
        var executor = new CapturingWorkflowDataExecutor();
        var workflow = new WorkflowDefinition
        {
            Name = "tenant-scoped",
            Trigger = new WorkflowTrigger { Type = "manual" },
            Steps = new[]
            {
                new WorkflowStep
                {
                    Name = "load",
                    Type = "query",
                    Payload = Json("""{ "table": "members", "id": 99 }"""),
                    Output = "member",
                },
            },
        };

        var result = await new WorkflowRunner(
                new Dictionary<string, WorkflowDefinition> { [workflow.Name] = workflow },
                executor)
            .RunAsync("tenant-scoped", new Dictionary<string, object?>(), new Dictionary<string, object?> { ["tenant_id"] = 2L });

        result.Succeeded.Should().BeTrue();
        result.Outputs["member"].Should().BeNull("the runner preserves the executor's tenant-filtered empty result");
    }

    [Fact]
    public async Task RunAsync_ParallelBranchesWithCompositeChildren_DoNotRaceOnTheSharedTrace()
    {
        // Regression: every parallel branch ran with an isolated context that SHARED the parent's
        // Trace List by reference. A branch whose step is itself composite (here a branch whose
        // `then` runs several query steps) appends to that List from a Task.WhenAll continuation, so
        // concurrent branches did unsynchronized List.Add — a data race that loses entries or throws
        // IndexOutOfRange during a resize. Each branch now owns its trace buffer, merged after the
        // barrier, so the nested entries are all present (exactly branches*inner) and none are null.
        const int branchCount = 32;
        const int innerPerBranch = 6;

        var innerSteps = string.Join(",", Enumerable.Range(0, innerPerBranch).Select(_ =>
            """{ "name": "inner", "type": "query", "payload": { "table": "members", "id": 1 } }"""));
        var branches = string.Join(",", Enumerable.Range(0, branchCount).Select(i =>
            $$"""{ "name": "b{{i}}", "type": "branch", "payload": { "condition": { "equals": { "left": 1, "right": 1 } }, "then": [ {{innerSteps}} ] } }"""));

        var workflow = new WorkflowDefinition
        {
            Name = "parallel-race",
            Trigger = new WorkflowTrigger { Type = "manual" },
            Steps = new[]
            {
                new WorkflowStep
                {
                    Name = "fan-out",
                    Type = "parallel",
                    Payload = Json($$"""{ "steps": [ {{branches}} ] }"""),
                },
            },
        };

        var runner = new WorkflowRunner(
            new Dictionary<string, WorkflowDefinition> { [workflow.Name] = workflow },
            new YieldingWorkflowDataExecutor());

        // Repeat: a race is probabilistic per run, so several iterations make a lingering shared-list
        // bug reliably surface (as a wrong count, a null hole, or a thrown resize exception).
        for (var iteration = 0; iteration < 20; iteration++)
        {
            var result = await runner.RunAsync(
                "parallel-race",
                new Dictionary<string, object?>(),
                new Dictionary<string, object?>());

            result.Succeeded.Should().BeTrue();
            result.Trace.Should().NotContainNulls("a torn List.Add can leave default null slots");
            result.Trace.Count(t => t.StepName == "inner")
                .Should().Be(branchCount * innerPerBranch,
                    "every nested trace entry from every branch must be recorded, none lost to a race");
        }
    }

    /// <summary>
    /// The trace of a <c>parallel</c> step held only the step itself, so it said neither what ran nor which
    /// branch failed.
    /// </summary>
    [Theory]
    [InlineData("members", true)]
    [InlineData("missing", false)]
    public async Task RunAsync_ParallelStep_TracesItsInnerStepsInDefinitionOrder(string middleTable, bool succeeds)
    {
        var executor = new CapturingWorkflowDataExecutor();
        executor.Rows[("members", "1")] = new Dictionary<string, object?> { ["member_id"] = 1L };
        var workflow = new WorkflowDefinition
        {
            Name = "fan-out",
            Trigger = new WorkflowTrigger { Type = "manual" },
            Steps = new[]
            {
                new WorkflowStep
                {
                    Name = "load",
                    Type = "parallel",
                    Payload = Json($$"""
                        { "steps": [
                          { "name": "first", "type": "query", "payload": { "table": "members", "id": 1 } },
                          { "name": "second", "type": "branch", "payload": { "condition": true, "then": [
                            { "name": "second-inner", "type": "query", "payload": { "table": "{{middleTable}}", "id": 1, "required": true } }] } },
                          { "name": "third", "type": "policy-check", "payload": { "table": "members", "action": "read" } }
                        ] }
                        """),
                },
            },
        };

        var result = await new WorkflowRunner(new Dictionary<string, WorkflowDefinition>(), executor)
            .RunAsync(workflow, new Dictionary<string, object?>(), new Dictionary<string, object?>());

        result.Trace.Select(t => (t.StepName, t.StepType, t.Succeeded)).Should().Equal(
            ("first", "query", true),
            ("second-inner", "query", succeeds),
            ("second", "branch", succeeds),
            ("third", "policy-check", true),
            ("load", "parallel", succeeds));
        result.Trace[0].Output.Should().BeSameAs(executor.Rows[("members", "1")]);
        result.Trace[1].Error.Should().Be(succeeds ? null : "Workflow row was not found.");
        result.Error.Should().Be(succeeds ? null : new WorkflowRunError("step_failed", "Workflow step failed.", "load"));
    }

    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    // Forces each query onto a thread-pool continuation (Task.Delay) so parallel branches genuinely
    // overlap, and is itself lock-free/allocation-only-on-the-stack so the harness never races and
    // taints the result — only the runner's own trace handling is under test.
    private sealed class YieldingWorkflowDataExecutor : IWorkflowDataExecutor
    {
        public async Task<IDictionary<string, object?>?> QuerySingleAsync(
            string table, object id, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
        {
            await Task.Delay(1).ConfigureAwait(false);
            return null;
        }

        public Task InsertAsync(string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<int> UpdateAsync(string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
            => Task.FromResult(1);

        public Task TransitionAsync(WorkflowTransition transition, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    [Fact]
    public async Task RunAsync_AuditStep_WritesAsTheEngine_WhileMutationStepsWriteAsTheCaller()
    {
        // The audit step ran as the caller, so `audit_log { policy-actions: read }` (the org-model
        // recipe that keeps clients out of the audit table) refused the workflow's own audit row.
        // It now writes as the engine, like the state-transition audit observer; a mutation step
        // still writes as the caller (the control), and the caller's own context is not marked.
        var executor = new ContextCapturingExecutor();
        var runner = new WorkflowRunner(new Dictionary<string, WorkflowDefinition>(), executor);
        var workflow = new WorkflowDefinition
        {
            Name = "audited",
            Trigger = new WorkflowTrigger { Type = "manual" },
            Steps = new[]
            {
                new WorkflowStep { Name = "write", Type = "mutation", Payload = Json("""{ "table": "members", "action": "insert", "values": { "name": "a" } }""") },
                new WorkflowStep { Name = "audit", Type = "audit", Payload = Json("""{ "action": "x", "entityType": "members", "entityId": "1" }""") },
            },
        };
        var caller = new Dictionary<string, object?> { ["user_id"] = "7", ["tenant_id"] = 3 };

        var result = await runner.RunAsync(workflow, new Dictionary<string, object?>(), caller);

        result.Succeeded.Should().BeTrue();
        var engine = BifrostQL.Core.Auth.PolicyIdentity.FromUserContext(executor.Contexts["audit_log"]);
        engine.IsEngine.Should().BeTrue("the audit row is the engine's bookkeeping");
        executor.Contexts["audit_log"]["tenant_id"].Should().Be(3, "the caller's tenant still scopes the audit row");
        BifrostQL.Core.Auth.PolicyIdentity.FromUserContext(executor.Contexts["members"]).IsEngine
            .Should().BeFalse("a mutation step writes as the caller");
        caller.Should().NotContainKey(BifrostQL.Core.Auth.PolicyIdentity.EngineContextKey);
    }

    private sealed class ContextCapturingExecutor : IWorkflowDataExecutor
    {
        public Dictionary<string, IDictionary<string, object?>> Contexts { get; } = new();

        public Task<IDictionary<string, object?>?> QuerySingleAsync(string table, object id, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
            => Task.FromResult<IDictionary<string, object?>?>(null);

        public Task InsertAsync(string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
        {
            Contexts[table] = userContext;
            return Task.CompletedTask;
        }

        public Task<int> UpdateAsync(string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
            => Task.FromResult(1);

        public Task TransitionAsync(WorkflowTransition transition, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class CapturingWorkflowDataExecutor : IWorkflowDataExecutor
    {
        public Dictionary<(string Table, string Id), IDictionary<string, object?>> Rows { get; } = new();
        public List<(string Table, object Id)> Queries { get; } = new();
        public List<(string Table, IDictionary<string, object?> Values)> Inserts { get; } = new();
        public List<(string Table, IDictionary<string, object?> Values)> Updates { get; } = new();
        public List<WorkflowTransition> Transitions { get; } = new();
        public bool FailQueries { get; init; }
        public List<CancellationToken> Tokens { get; } = new();

        public Task<IDictionary<string, object?>?> QuerySingleAsync(
            string table,
            object id,
            IDictionary<string, object?> userContext,
            CancellationToken cancellationToken = default)
        {
            Tokens.Add(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (FailQueries)
                throw new InvalidOperationException("query failed");

            Queries.Add((table, id));
            Rows.TryGetValue((table, id.ToString() ?? string.Empty), out var row);
            return Task.FromResult(row);
        }

        public Task InsertAsync(string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
        {
            Tokens.Add(cancellationToken);
            Inserts.Add((table, ToDictionary(values)));
            return Task.CompletedTask;
        }

        public Task<int> UpdateAsync(string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
        {
            Tokens.Add(cancellationToken);
            var dictionary = ToDictionary(values);
            Updates.Add((table, dictionary));

            if (dictionary.TryGetValue("member_id", out var id))
                Rows[(table, id?.ToString() ?? string.Empty)] = dictionary;

            return Task.FromResult(1);
        }

        public Task TransitionAsync(WorkflowTransition transition, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
        {
            Tokens.Add(cancellationToken);
            Transitions.Add(transition);
            var key = (transition.Table, transition.Id.ToString() ?? string.Empty);
            if (Rows.TryGetValue(key, out var row))
                row[transition.StateColumn] = transition.To;
            return Task.CompletedTask;
        }

        private static IDictionary<string, object?> ToDictionary(object values)
            => values as IDictionary<string, object?>
               ?? throw new InvalidOperationException("Expected dictionary values.");
    }
}
