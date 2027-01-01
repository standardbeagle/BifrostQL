using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Server.SchemaReload;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BifrostQL.Mcp
{
    /// <summary>A front door that serves the declarative tools: its endpoint and, through its options, its pinned profile.</summary>
    internal sealed record McpServedSurface(string? Endpoint, McpAuthOptions Options);

    /// <summary>
    /// Checks the declarative tool document against the model of each endpoint (and pinned profile)
    /// an MCP front door serves: at host start (a mismatch refuses to start) and before every schema
    /// reload swaps a new model in (a mismatch fails that reload the same way, and the previous
    /// model, which the tools match, stays).
    /// </summary>
    public sealed class DeclarativeToolDocumentValidator(
        DeclarativeToolDocumentProvider documents,
        IQueryIntentExecutor executor) : IHostedService, ISchemaReloadCheck
    {
        private readonly IServiceProvider? _services;

        internal DeclarativeToolDocumentValidator(
            DeclarativeToolDocumentProvider documents, IQueryIntentExecutor executor, IServiceProvider services)
            : this(documents, executor)
            => _services = services;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            var document = await documents.GetAsync(cancellationToken);
            var served = ServedSurfaces();
            // No front door registered (an embedding host): the single endpoint's model.
            if (served.Count == 0)
            {
                ThrowIfInvalid(document, await executor.GetModelAsync());
                return;
            }

            foreach (var surface in served)
            {
                ThrowIfInvalid(document, await executor.GetModelAsync(surface.Endpoint));
                var profile = BifrostMcpAdapter.RequirePinnedProfile(
                    _services!, surface.Options, nameof(DeclarativeToolDocumentValidator));
                if (profile is not null)
                    ThrowIfInvalid(document, await executor.GetModelAsync(surface.Endpoint,
                        new Dictionary<string, object?> { [BifrostProfile.UserContextKey] = profile }));
            }
        }

        private IReadOnlyList<McpServedSurface> ServedSurfaces()
        {
            if (_services is null)
                return [];
            var served = _services.GetServices<McpServedSurface>().ToList();
            // The stdio adapter is registered by type (AddProtocolAdapter), so it is asked.
            if (_services.GetService<IServiceProviderIsService>()?.IsService(typeof(BifrostMcpAdapter)) == true)
                served.Add(_services.GetRequiredService<BifrostMcpAdapter>().ServedSurface);
            return served;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>
        /// A reload of an endpoint no front door serves the tools from is not checked. With no
        /// front door, startup checked the sole endpoint's model, so any reload is that one.
        /// </summary>
        async Task ISchemaReloadCheck.CheckAsync(string endpoint, IDbModel model, CancellationToken cancellationToken)
        {
            var served = ServedSurfaces();
            if (served.Count != 0 && !served.Any(surface => surface.Endpoint is null ||
                    string.Equals(surface.Endpoint, endpoint, StringComparison.OrdinalIgnoreCase)))
                return;
            ThrowIfInvalid(await documents.GetAsync(cancellationToken), model);
        }

        private static void ThrowIfInvalid(DeclarativeToolDocument document, IDbModel model)
        {
            var errors = Validate(document, model);
            if (errors.Count != 0)
                throw new InvalidOperationException(
                    "Declarative MCP tool document validation failed:" + Environment.NewLine +
                    string.Join(Environment.NewLine, errors.Select(error => $"- {error}")));
        }

        public static IReadOnlyList<string> Validate(DeclarativeToolDocument document, IDbModel model)
        {
            var errors = new List<string>();
            foreach (var tool in document.Tools)
                ValidateTool(tool, model, errors);
            return errors;
        }

        /// <summary>The problems <paramref name="tool"/> has against <paramref name="model"/>; empty when it matches.</summary>
        internal static IReadOnlyList<string> Validate(DeclarativeToolDefinition tool, IDbModel model)
        {
            var errors = new List<string>();
            ValidateTool(tool, model, errors);
            return errors;
        }

        private static void ValidateTool(DeclarativeToolDefinition tool, IDbModel model, List<string> errors)
        {
            var before = errors.Count;
            ValidateReferences(tool, model, errors);
            if (errors.Count == before)
                Compile(tool, model, errors);
        }

        // What tools/list and a call build from the definition, so a tool that starts also lists
        // and compiles. The reference checks come first: they report every mistake at once.
        private static void Compile(DeclarativeToolDefinition tool, IDbModel model, List<string> errors)
        {
            try
            {
                if (tool.IsMutation)
                {
                    DeclarativeMutationTool.BuildTool(tool);
                    return;
                }
                DeclarativeQueryToolCompiler.Check(tool, model);
                DeclarativeToolSurface.BuildTool(tool, model);
            }
            catch (InvalidOperationException ex)
            {
                errors.Add(ex.Message);
            }
        }

        // A second result under one name replaces the first in the returned row.
        private static void CheckResultNames(DeclarativeToolDefinition tool, IDbTable table, List<string> errors)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fields = tool.Root.Fields.Select(field =>
                table.ColumnLookup.TryGetValue(field, out var column) || table.GraphQlLookup.TryGetValue(field, out column)
                    ? column.DbName
                    : field);
            var included = tool.Include.SelectMany(include =>
            {
                var results = new List<string>();
                if (include.Fields is not null) results.Add(include.As);
                if (include.Aggregate is { } aggregate)
                {
                    if (aggregate.Count) results.Add($"{include.As}_count");
                    if (aggregate.Sum is not null) results.Add($"{include.As}_sum");
                    if (aggregate.Avg is not null) results.Add($"{include.As}_avg");
                    if (aggregate.Min is not null) results.Add($"{include.As}_min");
                    if (aggregate.Max is not null) results.Add($"{include.As}_max");
                }
                return results;
            });
            foreach (var name in fields.Concat(included))
            {
                if (!names.Add(name))
                    errors.Add($"Tool '{tool.Name}' returns the name '{name}' more than once.");
            }
        }

        private static void ValidateReferences(DeclarativeToolDefinition tool, IDbModel model, List<string> errors)
        {
            var prefix = $"Tool '{tool.Name}'";
            foreach (var (name, parameter) in tool.Params)
            {
                if (parameter.Type == "id" && parameter.Table is { } parameterTable &&
                    FindTable(model, parameterTable) is null)
                    errors.Add($"{prefix} at params.{name}.table references unknown table '{parameterTable}'.");
                if (parameter.Type == "enum" && parameter.Default is { } defaultValue && parameter.Values is { } values &&
                    (defaultValue.ValueKind != JsonValueKind.String || !values.Contains(defaultValue.GetString()!, StringComparer.Ordinal)))
                    errors.Add($"{prefix} at params.{name}.default references value '{defaultValue}' outside enum values.");
            }

            CheckParameterUse(tool, errors);

            if (tool.Mutation is { } mutation)
            {
                ValidateMutationTool(tool, mutation, model, errors);
                return;
            }

            if (!tool.Params.ContainsKey(tool.Root.ById))
                errors.Add($"{prefix} at root.byId references undeclared parameter '{tool.Root.ById}'.");

            var table = FindTable(model, tool.Root.Table);
            if (table is null)
            {
                errors.Add($"{prefix} at root.table references unknown table '{tool.Root.Table}'.");
                return;
            }

            foreach (var field in tool.Root.Fields)
                CheckColumn(table, field, $"{prefix} at root.fields", errors);
            CheckResultNames(tool, table, errors);

            for (var index = 0; index < tool.Include.Count; index++)
            {
                var include = tool.Include[index];
                var path = $"{prefix} at include[{index}]";
                var related = ResolveRelatedTable(table, include.Relation);
                if (related is null)
                {
                    errors.Add($"{path}.relation references unknown relation '{include.Relation}'.");
                    continue;
                }

                foreach (var field in include.Fields ?? [])
                    CheckColumn(related, field, $"{path}.fields", errors);
                if (include.Filter is { ValueKind: JsonValueKind.Object } filter)
                {
                    ValidateFilterColumns(filter, related, $"{path}.filter", errors);
                    CheckNoParameterReference(tool, filter, $"{path}.filter", errors);
                }
                if (include.Aggregate is { } aggregate)
                {
                    foreach (var (operation, column) in new[]
                    {
                        ("sum", aggregate.Sum), ("avg", aggregate.Avg),
                        ("min", aggregate.Min), ("max", aggregate.Max),
                    })
                    {
                        if (column is null)
                            continue;
                        CheckColumn(related, column, $"{path}.aggregate.{operation}", errors);
                        if (operation is "sum" or "avg")
                            CheckNumeric(model, related, column, $"{path}.aggregate.{operation}", errors);
                    }
                }
            }
        }

        // A parameter is advertised to the caller, so one the tool never reads, or a default it
        // never applies, is a promise the call does not keep.
        private static void CheckParameterUse(DeclarativeToolDefinition tool, List<string> errors)
        {
            var byId = tool.Mutation is { } mutation ? mutation.ById : tool.Root.ById;
            var used = new HashSet<string>(StringComparer.Ordinal);
            if (byId is not null)
                used.Add(byId);
            if (tool.Mutation is { } write)
                used.UnionWith(write.Values.Values.Select(TryParameterReference).OfType<string>());
            else if (tool.Include.Any(include => include.DetailGate == "full"))
                used.Add("detail");

            foreach (var (name, parameter) in tool.Params)
            {
                var path = $"Tool '{tool.Name}' at params.{name}";
                if (!used.Contains(name))
                    errors.Add($"{path} is declared but never used.");
                else if (parameter.Default is not { } value)
                    continue;
                else if (name == byId)
                    errors.Add($"{path}.default is ignored: a byId parameter must be sent on every call.");
                else if (parameter.Type != "enum" && !MatchesType(tool.Name, name, value, parameter))
                    errors.Add($"{path}.default must be a value of the declared type '{parameter.Type}'.");
            }
        }

        // The rule a call's argument meets, so a default cannot bind what a caller could not send.
        private static bool MatchesType(
            string toolName, string name, JsonElement value, DeclarativeToolParameter parameter)
        {
            if (parameter.Type == "id")
                return value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Array;
            try
            {
                DeclarativeMutationTool.ValidateArgument(toolName, name, value, parameter);
                return true;
            }
            catch (ToolPromptException)
            {
                return false;
            }
        }

        // A filter is fixed text: "$name" there is matched as written, never replaced.
        private static void CheckNoParameterReference(
            DeclarativeToolDefinition tool, JsonElement filter, string path, List<string> errors)
        {
            if (TryParameterReference(filter) is { } name && tool.Params.ContainsKey(name))
                errors.Add($"{path} uses '${name}', but a filter cannot use parameters; the text would be matched as written.");
            else if (filter.ValueKind == JsonValueKind.Object)
                foreach (var property in filter.EnumerateObject())
                    CheckNoParameterReference(tool, property.Value, path, errors);
            else if (filter.ValueKind == JsonValueKind.Array)
                foreach (var item in filter.EnumerateArray())
                    CheckNoParameterReference(tool, item, path, errors);
        }

        // An unknown column is CheckColumn's to report.
        private static void CheckNumeric(
            IDbModel model, IDbTable table, string name, string path, List<string> errors)
        {
            var column = table.Columns.FirstOrDefault(candidate =>
                string.Equals(candidate.DbName, name, StringComparison.OrdinalIgnoreCase));
            if (column is not null &&
                !AggregateSurface.IsNumeric(model.TypeMapper.GetGraphQlType(column.EffectiveDataType)))
                errors.Add($"{path} column '{name}' is not numeric.");
        }

        private static void ValidateMutationTool(
            DeclarativeToolDefinition tool, DeclarativeToolMutation mutation, IDbModel model, List<string> errors)
        {
            var prefix = $"Tool '{tool.Name}'";
            var table = FindTable(model, mutation.Table);
            if (table is null)
            {
                errors.Add($"{prefix} at mutation.table references unknown table '{mutation.Table}'.");
                return;
            }

            // Column-value targets must be real columns; a $param reference must name a
            // declared parameter (a fixed literal is any other JSON value).
            foreach (var (column, value) in mutation.Values)
            {
                CheckColumn(table, column, $"{prefix} at mutation.values", errors);
                if (TryParameterReference(value) is { } parameterName && !tool.Params.ContainsKey(parameterName))
                    errors.Add($"{prefix} at mutation.values.{column} references undeclared parameter '${parameterName}'.");
            }

            // Update/delete address a row by a declared id parameter.
            if (mutation.ById is { } byId)
            {
                if (!tool.Params.TryGetValue(byId, out var parameter))
                    errors.Add($"{prefix} at mutation.byId references undeclared parameter '{byId}'.");
                else if (!string.Equals(parameter.Type, "id", StringComparison.Ordinal))
                    errors.Add($"{prefix} at mutation.byId parameter '{byId}' must have type 'id'.");
                else if (!table.KeyColumns.Any())
                    errors.Add($"{prefix} at mutation.byId requires a primary key on '{mutation.Table}', which has none.");
            }
        }

        /// <summary>A JSON string of the form <c>$name</c> is a parameter reference; returns the name (or null).</summary>
        internal static string? TryParameterReference(JsonElement value) =>
            value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 1 } text && text[0] == '$'
                ? text[1..]
                : null;

        private static IDbTable? FindTable(IDbModel model, string qualifiedName) =>
            model.Tables.FirstOrDefault(candidate =>
                string.Equals($"{candidate.TableSchema}.{candidate.DbName}", qualifiedName, StringComparison.OrdinalIgnoreCase));

        private static IDbTable? ResolveRelatedTable(IDbTable table, string relation)
        {
            if (table.SingleLinks.TryGetValue(relation, out var single) || table.MultiLinks.TryGetValue(relation, out single))
                return ReferenceEquals(single.ParentTable, table) ? single.ChildTable : single.ParentTable;
            return table.ManyToManyLinks.TryGetValue(relation, out var many) ? many.TargetTable : null;
        }

        private static void ValidateFilterColumns(JsonElement filter, IDbTable table, string path, List<string> errors)
        {
            foreach (var property in filter.EnumerateObject())
            {
                if (property.Name is "and" or "or" && property.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var child in property.Value.EnumerateArray())
                        if (child.ValueKind == JsonValueKind.Object)
                            ValidateFilterColumns(child, table, path, errors);
                    continue;
                }
                CheckColumn(table, property.Name, path, errors);
            }
        }

        private static void CheckColumn(IDbTable table, string column, string path, List<string> errors)
        {
            if (!table.ColumnLookup.ContainsKey(column) && !table.GraphQlLookup.ContainsKey(column))
                errors.Add($"{path} references unknown column '{column}' on table '{table.TableSchema}.{table.DbName}'.");
        }
    }
}
