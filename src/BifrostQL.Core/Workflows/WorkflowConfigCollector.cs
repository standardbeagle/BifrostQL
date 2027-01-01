using BifrostQL.Core.AppMetadata;
using BifrostQL.Core.Model;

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
