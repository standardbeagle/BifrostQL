using System.Text.Json;
using BifrostQL.Core.AppMetadata;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;

namespace BifrostQL.Core.Workflows;

/// <summary>
/// Extracts and validates workflow definitions from the app-metadata overlay.
/// </summary>
public static class WorkflowConfigCollector
{
    private const string ErrorMessage = "Invalid workflow metadata.";

    private static readonly HashSet<string> TriggerTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "manual",
        "on-mutation",
        "on-state-transition",
        "scheduled",
    };

    private static readonly HashSet<string> StepTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "query",
        "mutation",
        "transition",
        "policy-check",
        "audit",
        "branch",
        "parallel",
    };

    public static IReadOnlyDictionary<string, WorkflowDefinition> FromOverlay(AppMetadataModel metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        var workflows = new Dictionary<string, WorkflowDefinition>(StringComparer.OrdinalIgnoreCase);
        if (metadata.Workflows is null)
            return workflows;

        foreach (var workflow in metadata.Workflows)
        {
            ValidateWorkflow(workflow);
            if (!workflows.TryAdd(workflow.Name, workflow))
                throw Invalid($"two workflows are named '{workflow.Name}'; names are compared without regard to case.");
        }

        return workflows;
    }

    public static IReadOnlyDictionary<string, WorkflowDefinition> FromJson(string json)
    {
        var metadata = WorkflowJson.DeserializeOverlay(json);
        return FromOverlay(metadata);
    }

    private static void ValidateWorkflow(WorkflowDefinition workflow)
    {
        if (workflow is null)
            throw Invalid("a workflow is null.");

        if (string.IsNullOrWhiteSpace(workflow.Name))
            throw Invalid("a workflow has no name.");

        if (workflow.Trigger is null
            || string.IsNullOrWhiteSpace(workflow.Trigger.Type)
            || !TriggerTypes.Contains(workflow.Trigger.Type))
        {
            throw Invalid($"workflow '{workflow.Name}' has no trigger of a known type.");
        }

        ValidateTrigger(workflow.Name, workflow.Trigger);

        if (workflow.Steps is null || workflow.Steps.Count == 0)
            throw Invalid($"workflow '{workflow.Name}' has no steps.");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in workflow.Steps)
        {
            ValidateStep(workflow.Name, step);
            if (!names.Add(step.Name))
                throw Invalid($"workflow '{workflow.Name}' has two steps named '{step.Name}'.");
        }
    }

    // The trigger host and the scheduler pass over a trigger that lacks what they match on, so one
    // that gets past this is a workflow that never starts and says nothing.
    private static void ValidateTrigger(string workflow, WorkflowTrigger trigger)
    {
        var payload = trigger.Payload is { ValueKind: JsonValueKind.Object } value ? value : default;
        switch (trigger.Type.ToLowerInvariant())
        {
            case "on-mutation":
                Require("table");
                var action = Require("action");
                if (!Enum.GetNames<MutationType>().Contains(action, StringComparer.OrdinalIgnoreCase))
                    throw Invalid($"the trigger of workflow '{workflow}' has the 'action' '{action}'; it must be insert, update or delete.");
                break;
            case "on-state-transition":
                Require("table");
                Require("from");
                Require("to");
                break;
            case "scheduled":
                var everyTick = payload.ValueKind == JsonValueKind.Object
                    && payload.TryGetProperty("runOnTick", out var runOnTick) && runOnTick.ValueKind == JsonValueKind.True;
                var interval = payload.ValueKind == JsonValueKind.Object
                    && payload.TryGetProperty("intervalSeconds", out var configured)
                    && configured.ValueKind == JsonValueKind.Number
                    && configured.TryGetInt32(out var seconds) && seconds > 0;
                if (!everyTick && !interval)
                    throw Invalid($"the trigger of workflow '{workflow}' needs 'runOnTick': true or a positive whole number 'intervalSeconds'.");
                break;
        }

        string Require(string key)
        {
            if (payload.ValueKind == JsonValueKind.Object
                && payload.TryGetProperty(key, out var found)
                && found.ValueKind == JsonValueKind.String
                && found.GetString() is { } text && !string.IsNullOrWhiteSpace(text))
                return text;
            throw Invalid($"the trigger of workflow '{workflow}' has no '{key}'.");
        }
    }

    private static void ValidateStep(string workflow, WorkflowStep step)
    {
        if (step is null)
            throw Invalid($"workflow '{workflow}' has a step that is null.");

        if (string.IsNullOrWhiteSpace(step.Name)
            || string.IsNullOrWhiteSpace(step.Type)
            || !StepTypes.Contains(step.Type))
        {
            throw Invalid($"workflow '{workflow}' has a step '{step.Name}' without a name or a known type.");
        }

        var requiredFields = RequiredPayloadFields(step.Type);
        if (requiredFields.Length == 0)
            return;

        if (step.Payload is null || step.Payload.Value.ValueKind != System.Text.Json.JsonValueKind.Object)
            throw Invalid($"step '{step.Name}' of workflow '{workflow}' has no payload.");

        foreach (var field in requiredFields)
        {
            if (!step.Payload.Value.TryGetProperty(field, out var value)
                || value.ValueKind is System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined)
            {
                throw Invalid($"the payload of step '{step.Name}' of workflow '{workflow}' has no '{field}'.");
            }
        }
    }

    // The message is a constant: a host may show it. The detail travels inside, for the log.
    private static InvalidOperationException Invalid(string detail)
        => new(ErrorMessage, new ModelConfigValidationException(detail));

    private static string[] RequiredPayloadFields(string type) => type.ToLowerInvariant() switch
    {
        "query" => new[] { "table" },
        "mutation" => new[] { "table", "values" },
        "transition" => new[] { "table", "from", "to" },
        "policy-check" => new[] { "table", "action" },
        "audit" => new[] { "action", "entityType", "entityId" },
        "branch" => new[] { "condition" },
        "parallel" => new[] { "steps" },
        _ => Array.Empty<string>(),
    };
}
