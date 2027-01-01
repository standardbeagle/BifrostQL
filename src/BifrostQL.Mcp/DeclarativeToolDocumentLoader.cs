using System.Text.Json;
using System.Diagnostics;

namespace BifrostQL.Mcp
{
    public sealed class DeclarativeToolDocumentLoader(
        IDeclarativeToolDocumentSource source,
        Action<string>? warningLogger = null)
    {
        private static readonly HashSet<string> DocumentKeys = ["version", "tools"];
        private static readonly HashSet<string> ToolKeys = ["name", "description", "params", "root", "include", "policy", "mutation"];
        private static readonly HashSet<string> ParameterKeys = ["type", "table", "description", "values", "default"];

        // The kinds the call-time binder and the input schema understand
        // (DeclarativeMutationTool.ValidateArgument, DeclarativeToolSurface). Any other spelling
        // used to load and then skip type checking, advertised as a string.
        private static readonly string[] ParameterTypes = ["id", "string", "int", "integer", "number", "bool", "boolean", "enum"];
        private static readonly HashSet<string> RootKeys = ["table", "byId", "fields"];
        private static readonly HashSet<string> IncludeKeys = ["relation", "as", "filter", "fields", "sort", "limit", "aggregate", "detailGate"];
        private static readonly HashSet<string> AggregateKeys = ["count", "sum", "avg", "min", "max"];
        private static readonly HashSet<string> PolicyKeys = ["hiddenFieldBehavior", "allowedRoles"];
        private static readonly HashSet<string> MutationKeys = ["table", "action", "values", "byId"];
        private static readonly HashSet<string> MutationActions = ["insert", "update", "delete"];

        public async Task<DeclarativeToolDocument> LoadAsync(CancellationToken cancellationToken)
        {
            try
            {
                await using var stream = await source.OpenReadAsync(cancellationToken);
                using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                ValidateShape(json.RootElement);
                return json.RootElement.Deserialize<DeclarativeToolDocument>(DeclarativeToolJson.Options)
                    ?? throw new InvalidOperationException("Tool document is empty.");
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException(
                    $"Failed to load declarative MCP tool document from '{source.Description}': {ex.Message}", ex);
            }
        }

        private void ValidateShape(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonException("Tool document root must be an object.");

            RejectUnknown(root, DocumentKeys, "tool document");
            if (!root.TryGetProperty("version", out var version))
                throw new JsonException("Tool document is missing required property 'version'.");
            if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var versionNumber) || versionNumber != 1)
                throw new JsonException($"Unsupported declarative MCP tool document version '{version}'. Expected version 1.");
            if (!root.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
                throw new JsonException("Tool document property 'tools' must be an array.");

            foreach (var tool in tools.EnumerateArray())
                ValidateTool(tool);
        }

        private void ValidateTool(JsonElement tool)
        {
            if (tool.ValueKind != JsonValueKind.Object)
                throw new JsonException("Each entry in 'tools' must be an object.");
            var name = tool.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString()
                : null;
            var label = string.IsNullOrWhiteSpace(name) ? "<unnamed>" : name;

            RejectUnknown(tool, ToolKeys, $"tool '{label}'");
            RequireString(tool, "name", $"tool '{label}'");
            RequireString(tool, "description", $"tool '{label}'");
            var description = tool.GetProperty("description").GetString()!;
            if (description.Trim().Length < 10)
                throw new JsonException($"Tool '{label}' description must be at least 10 characters long.");
            RequireObject(tool, "params", $"tool '{label}'", required: false, out var parameters);
            if (parameters is { } parameterObject)
            {
                foreach (var parameter in parameterObject.EnumerateObject())
                {
                    if (parameter.Value.ValueKind != JsonValueKind.Object)
                        throw new JsonException($"Tool '{label}' parameter '{parameter.Name}' must be an object.");
                    RejectUnknown(parameter.Value, ParameterKeys, $"tool '{label}' parameter '{parameter.Name}'");
                    RequireString(parameter.Value, "type", $"tool '{label}' parameter '{parameter.Name}'");
                    var parameterType = parameter.Value.GetProperty("type").GetString();
                    if (!ParameterTypes.Contains(parameterType!))
                        throw new JsonException(
                            $"Tool '{label}' parameter '{parameter.Name}' type must be one of {string.Join(", ", ParameterTypes)}.");
                    if (!parameter.Value.TryGetProperty("description", out var parameterDescription) ||
                        parameterDescription.ValueKind != JsonValueKind.String ||
                        string.IsNullOrWhiteSpace(parameterDescription.GetString()))
                    {
                        var warning = $"Declarative MCP tool '{label}' parameter '{parameter.Name}' has no description.";
                        if (warningLogger is null) Trace.TraceWarning(warning);
                        else warningLogger(warning);
                    }
                }
            }

            // A tool declares EITHER a read root OR a write mutation, never both.
            var hasMutation = tool.TryGetProperty("mutation", out var mutation);
            if (hasMutation)
            {
                if (tool.TryGetProperty("root", out _) || tool.TryGetProperty("include", out _))
                    throw new JsonException($"Tool '{label}' declares 'mutation'; it must not also declare 'root' or 'include'.");
                ValidateMutation(mutation, label);
                if (tool.TryGetProperty("policy", out var mutationPolicy))
                {
                    ValidatePolicy(mutationPolicy, label);
                }
                return;
            }

            RequireObject(tool, "root", $"tool '{label}'", required: true, out var root);
            RejectUnknown(root!.Value, RootKeys, $"tool '{label}' root");
            RequireString(root.Value, "table", $"tool '{label}' root");
            RequireString(root.Value, "byId", $"tool '{label}' root");
            RequireArray(root.Value, "fields", $"tool '{label}' root");

            if (tool.TryGetProperty("include", out var includes))
            {
                if (includes.ValueKind != JsonValueKind.Array)
                    throw new JsonException($"Tool '{label}' property 'include' must be an array.");
                foreach (var include in includes.EnumerateArray())
                {
                    if (include.ValueKind != JsonValueKind.Object)
                        throw new JsonException($"Tool '{label}' include entries must be objects.");
                    RejectUnknown(include, IncludeKeys, $"tool '{label}' include");
                    RequireString(include, "relation", $"tool '{label}' include");
                    RequireString(include, "as", $"tool '{label}' include");
                    if (include.TryGetProperty("aggregate", out var aggregate))
                    {
                        if (aggregate.ValueKind != JsonValueKind.Object)
                            throw new JsonException($"Tool '{label}' include property 'aggregate' must be an object.");
                        RejectUnknown(aggregate, AggregateKeys, $"tool '{label}' include aggregate");
                    }
                    ValidateDetailGate(include, label);
                    ValidateLimit(include, label);
                    ValidateIncludeReturnsSomething(include, label);
                }
                if (includes.EnumerateArray().Any(include =>
                        include.TryGetProperty("detailGate", out var gate) && gate.GetString() == "full") &&
                    parameters is { } parameterSet && parameterSet.TryGetProperty("detail", out var detailParameter))
                {
                    var validValues = detailParameter.TryGetProperty("values", out var values) &&
                        values.ValueKind == JsonValueKind.Array &&
                        values.EnumerateArray().Select(value => value.GetString()).SequenceEqual(["summary", "full"]);
                    if (detailParameter.GetProperty("type").GetString() != "enum" || !validValues)
                        throw new JsonException($"Tool '{label}' parameter 'detail' is reserved for detail gating and must be enum [summary, full].");
                }
            }

            if (tool.TryGetProperty("policy", out var policy))
                ValidatePolicy(policy, label);
        }

        // Any other value used to be ignored, which returns the gated data by default.
        private static void ValidateDetailGate(JsonElement include, string label)
        {
            if (include.TryGetProperty("detailGate", out var gate) && gate.ValueKind != JsonValueKind.Null &&
                (gate.ValueKind != JsonValueKind.String || gate.GetString() != "full"))
                throw new JsonException($"Tool '{label}' include property 'detailGate' must be \"full\" or absent.");
        }

        // A limit below 1 used to mean the 200-row cap, the opposite of what it reads as.
        private static void ValidateLimit(JsonElement include, string label)
        {
            if (include.TryGetProperty("limit", out var limit) && limit.ValueKind == JsonValueKind.Number &&
                limit.TryGetDouble(out var value) && value < 1)
                throw new JsonException($"Tool '{label}' include property 'limit' must be at least 1.");
        }

        // An include returns rows (fields), measures (aggregate), or both.
        private static void ValidateIncludeReturnsSomething(JsonElement include, string label)
        {
            var hasFields = include.TryGetProperty("fields", out var fields) && fields.ValueKind != JsonValueKind.Null;
            if (hasFields && (fields.ValueKind != JsonValueKind.Array || fields.GetArrayLength() == 0))
                throw new JsonException($"Tool '{label}' include property 'fields' must name at least one column.");
            var hasMeasure = include.TryGetProperty("aggregate", out var aggregate) &&
                aggregate.EnumerateObject().Any(measure =>
                    measure.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.False));
            if (!hasFields && !hasMeasure)
                throw new JsonException($"Tool '{label}' include declares neither 'fields' nor an 'aggregate' measure, so it returns nothing.");
        }

        /// <summary>
        /// Shape-checks a tool's <c>policy</c> block. <c>allowedRoles</c> is enforced by
        /// <see cref="McpToolAccessGate"/>; <c>hiddenFieldBehavior</c> is NOT implemented
        /// by anything, so declaring it FAILS THE LOAD rather than being accepted and
        /// silently ignored — a security-shaped setting that reads as active while doing
        /// nothing is the worse failure mode. The key stays in the known-key set so the
        /// author gets this precise diagnostic instead of a bare "unknown property".
        /// </summary>
        private static void ValidatePolicy(JsonElement policy, string label)
        {
            if (policy.ValueKind != JsonValueKind.Object)
                throw new JsonException($"Tool '{label}' property 'policy' must be an object.");
            RejectUnknown(policy, PolicyKeys, $"tool '{label}' policy");

            if (policy.TryGetProperty("hiddenFieldBehavior", out _))
                throw new JsonException(
                    $"Tool '{label}' policy declares 'hiddenFieldBehavior', which is reserved and NOT enforced: " +
                    "how a policy-hidden field is represented is decided by the server's transformer pipeline " +
                    "(a read-denied column rejects the read; it is not omitted). Remove the key rather than " +
                    "relying on a setting that has no effect.");

            if (policy.TryGetProperty("allowedRoles", out var allowedRoles))
            {
                if (allowedRoles.ValueKind != JsonValueKind.Array)
                    throw new JsonException($"Tool '{label}' policy property 'allowedRoles' must be an array of role names.");
                foreach (var role in allowedRoles.EnumerateArray())
                {
                    if (role.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(role.GetString()))
                        throw new JsonException($"Tool '{label}' policy property 'allowedRoles' must contain only non-empty role names.");
                }
            }
        }

        private void ValidateMutation(JsonElement mutation, string label)
        {
            if (mutation.ValueKind != JsonValueKind.Object)
                throw new JsonException($"Tool '{label}' property 'mutation' must be an object.");
            RejectUnknown(mutation, MutationKeys, $"tool '{label}' mutation");
            RequireString(mutation, "table", $"tool '{label}' mutation");
            RequireString(mutation, "action", $"tool '{label}' mutation");
            var action = mutation.GetProperty("action").GetString()!;
            if (!MutationActions.Contains(action))
                throw new JsonException($"Tool '{label}' mutation action '{action}' must be one of insert, update, delete.");

            var hasValues = mutation.TryGetProperty("values", out var values);
            if (action is "insert" or "update")
            {
                if (!hasValues || values.ValueKind != JsonValueKind.Object)
                    throw new JsonException($"Tool '{label}' {action} mutation requires an object 'values' map.");
                if (!values.EnumerateObject().Any())
                    throw new JsonException($"Tool '{label}' {action} mutation 'values' must map at least one column.");
            }
            else if (hasValues)
            {
                throw new JsonException($"Tool '{label}' delete mutation must not declare 'values'.");
            }

            var hasById = mutation.TryGetProperty("byId", out var byId);
            if (action is "update" or "delete")
            {
                if (!hasById || byId.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(byId.GetString()))
                    throw new JsonException($"Tool '{label}' {action} mutation requires a string 'byId' parameter reference.");
            }
            else if (hasById)
            {
                throw new JsonException($"Tool '{label}' insert mutation must not declare 'byId' (a new row has no addressed identity).");
            }
        }

        private static void RejectUnknown(JsonElement value, HashSet<string> allowed, string location)
        {
            foreach (var property in value.EnumerateObject())
            {
                if (!allowed.Contains(property.Name))
                    throw new JsonException($"Unknown property '{property.Name}' in {location}.");
            }
        }

        private static void RequireString(JsonElement value, string propertyName, string location)
        {
            if (!value.TryGetProperty(propertyName, out var property) ||
                property.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(property.GetString()))
                throw new JsonException($"{location} requires a non-empty string property '{propertyName}'.");
        }

        private static void RequireArray(JsonElement value, string propertyName, string location)
        {
            if (!value.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.Array)
                throw new JsonException($"{location} requires array property '{propertyName}'.");
        }

        private static void RequireObject(
            JsonElement value,
            string propertyName,
            string location,
            bool required,
            out JsonElement? result)
        {
            result = null;
            if (!value.TryGetProperty(propertyName, out var property))
            {
                if (required)
                    throw new JsonException($"{location} requires object property '{propertyName}'.");
                return;
            }
            if (property.ValueKind != JsonValueKind.Object)
                throw new JsonException($"{location} property '{propertyName}' must be an object.");
            result = property;
        }
    }
}
