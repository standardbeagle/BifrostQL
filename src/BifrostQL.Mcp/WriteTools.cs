using System.Text.Json;
using System.Text.Json.Nodes;
using BifrostQL.Core.Resolvers;
using ModelContextProtocol.Protocol;
using static BifrostQL.Mcp.ToolJson;
using BifrostQL.Core.Auth;

namespace BifrostQL.Mcp
{
    /// <summary>
    /// The MCP write surface: <c>bifrost_insert</c>, <c>bifrost_update</c>, and
    /// <c>bifrost_delete</c>, each routed EXCLUSIVELY through
    /// <see cref="IMutationIntentExecutor"/> (→ the full <c>TableMutationPipeline</c>:
    /// tenant scoping, audit actor resolution, soft-delete rewrite,
    /// field-encryption-on-write, CDC/history hooks). This mirrors the read tools'
    /// contract on the write side: there is no code path here that renders SQL,
    /// builds a WHERE predicate, or special-cases soft-delete — the adapter supplies
    /// only the table, the caller's column values, the positional primary key, and
    /// the session's user context, and the pipeline decides every security-relevant
    /// outcome (see protocol-adapter-security invariant 7).
    ///
    /// <para><b>Fail-closed by construction.</b> The whole surface is OFF unless a
    /// deployment sets <see cref="McpAuthOptions.EnableWrites"/>. When disabled the
    /// three tools are never listed, so a disabled surface builds zero intent and
    /// cannot be probed for behavior; enabling it is a posture change the adapter
    /// logs as a startup warning (mirroring the RESP <c>EnableWrites</c> opt-in).</para>
    /// </summary>
    internal static class WriteTools
    {
        internal const string InsertToolName = "bifrost_insert";
        internal const string UpdateToolName = "bifrost_update";
        internal const string DeleteToolName = "bifrost_delete";

        /// <summary>
        /// The optional argument carrying the caller's operation id: MCP has no request headers of
        /// its own, so the tool call is the unit that carries it. It becomes
        /// <see cref="MutationIntent.OperationId"/>, which the pipeline records and replays.
        /// </summary>
        internal const string OperationIdArgument = "operation_id";

        internal static bool IsWriteTool(string? name) =>
            name is InsertToolName or UpdateToolName or DeleteToolName;

        private static readonly JsonElement InsertInputSchema = ParseSchema(
            """
            {
              "type": "object",
              "properties": {
                "table": { "type": "string", "description": "Database table name exactly as listed by bifrost_schema_overview." },
                "values": { "type": "object", "description": "Column values for the new row, keyed by column name. Server-enforced columns (tenant id) are pinned by the pipeline and cannot be overridden." },
                "operation_id": { "type": "string", "description": "Optional. Your id for this write (max 200 characters). On a table that records operation ids, repeating the call with the same id and the same arguments returns the recorded result instead of writing again; send it again only when a call's answer never arrived, and use a new id for a new write." }
              },
              "required": ["table", "values"],
              "additionalProperties": false
            }
            """);

        private static readonly JsonElement UpdateInputSchema = ParseSchema(
            """
            {
              "type": "object",
              "properties": {
                "table": { "type": "string", "description": "Database table name exactly as listed by bifrost_schema_overview." },
                "id": { "description": "Primary-key value of the row to update. Composite keys: an array in primary-key column order, or a 'v1|v2' delimited string. Never just the first key column." },
                "set": { "type": "object", "description": "Column values to change, keyed by column name." },
                "operation_id": { "type": "string", "description": "Optional. Your id for this write (max 200 characters). On a table that records operation ids, repeating the call with the same id and the same arguments returns the recorded result instead of writing again; send it again only when a call's answer never arrived, and use a new id for a new write." }
              },
              "required": ["table", "id", "set"],
              "additionalProperties": false
            }
            """);

        private static readonly JsonElement DeleteInputSchema = ParseSchema(
            """
            {
              "type": "object",
              "properties": {
                "table": { "type": "string", "description": "Database table name exactly as listed by bifrost_schema_overview." },
                "id": { "description": "Primary-key value of the row to delete. Composite keys: an array in primary-key column order, or a 'v1|v2' delimited string. On a soft-delete table the row is marked deleted, not physically removed." },
                "operation_id": { "type": "string", "description": "Optional. Your id for this write (max 200 characters). On a table that records operation ids, repeating the call with the same id and the same arguments returns the recorded result instead of writing again; send it again only when a call's answer never arrived, and use a new id for a new write." }
              },
              "required": ["table", "id"],
              "additionalProperties": false
            }
            """);

        private static readonly JsonElement WriteOutputSchema = ParseSchema(
            """
            {
              "type": "object",
              "properties": {
                "table": { "type": "string" },
                "action": { "type": "string", "enum": ["insert", "update", "delete"] },
                "result": { "description": "Insert: the generated identity. Update/Delete: the number of rows affected within your access scope (0 when the row is outside it)." }
              },
              "required": ["table", "action", "result"]
            }
            """);

        internal static IEnumerable<Tool> ToolDefinitions()
        {
            yield return new Tool
            {
                Name = InsertToolName,
                Title = "Insert a row",
                Description =
                    "Insert one new row. The write passes through the server's mutation pipeline — tenant id is " +
                    "pinned to your identity (any client-supplied tenant value is overridden), and all validation, " +
                    "encryption-on-write and audit hooks apply. Returns the generated identity.",
                InputSchema = InsertInputSchema,
                OutputSchema = WriteOutputSchema,
                Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = false },
            };
            yield return new Tool
            {
                Name = UpdateToolName,
                Title = "Update a row by primary key",
                Description =
                    "Update one row addressed by its primary key. The pipeline ANDs your tenant scope onto the " +
                    "write, so a row outside your scope matches nothing and affects zero rows. Returns the number " +
                    "of rows affected.",
                InputSchema = UpdateInputSchema,
                OutputSchema = WriteOutputSchema,
                Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = true },
            };
            yield return new Tool
            {
                Name = DeleteToolName,
                Title = "Delete a row by primary key",
                Description =
                    "Delete one row addressed by its primary key. On a table configured for soft-delete the row is " +
                    "marked deleted (not physically removed); the pipeline decides. Your tenant scope is applied, so " +
                    "a row outside your scope affects zero rows. Returns the number of rows affected.",
                InputSchema = DeleteInputSchema,
                OutputSchema = WriteOutputSchema,
                Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = true },
            };
        }

        internal static async Task<JsonObject> ExecuteAsync(
            IQueryIntentExecutor executor,
            IMutationIntentExecutor mutationExecutor,
            string? endpoint,
            Func<CancellationToken, ValueTask<IDictionary<string, object?>>> userContextProvider,
            CallToolRequestParams parameters,
            CancellationToken cancellationToken)
        {
            var args = parameters.Arguments;
            var requestedTable = GetStringArgument(args, "table")
                ?? throw new ToolPromptException(
                    "Missing required argument 'table'. Call bifrost_schema_overview to list the available tables.");

            // Resolve the name against the model BEFORE building any intent. Handing the raw
            // string to the pipeline meant an unknown table surfaced as the model's
            // ArgumentOutOfRangeException — outside the funnel's mapped condition set, so it
            // reached the wire in a shape no read tool produces for the same condition
            // (invariants 9/10). ResolveTable answers it with the read tools' own prompt, listing
            // only tables this caller may read. A table it may write but not read still resolves:
            // read visibility is not a write gate. One closed to it both ways is an unknown table.
            var userContext = await userContextProvider(cancellationToken).ConfigureAwait(false);
            var model = await executor.GetModelAsync(endpoint, userContext);
            var table = ResolveTable(model, userContext, requestedTable, ActionOf(parameters.Name));
            var tableName = table.DbName;
            // The intent names the resolved table schema-qualified: a bare DbName that another
            // schema shares is ambiguous to the executor, so such a table could never be written.
            var intentTable = MutationIntent.TableNameOf(table);
            var keyColumnCount = table.KeyColumns.Count();

            var intent = parameters.Name switch
            {
                InsertToolName => BuildInsert(intentTable, args, endpoint, userContext),
                UpdateToolName => BuildUpdate(intentTable, args, endpoint, userContext, keyColumnCount),
                DeleteToolName => BuildDelete(intentTable, args, endpoint, userContext, keyColumnCount),
                _ => throw new ToolPromptException($"Unknown write tool '{parameters.Name}'."),
            };

            var result = await mutationExecutor.ExecuteAsync(intent, cancellationToken);

            // Insert reports the generated identity; update/delete report the real
            // affected-row count. For a single-key update the pipeline's Value is the
            // KEY, never a count — invariant 8(b) — so surface AffectedRows for update
            // and the delete's Value (which already IS the affected count).
            var (action, resultValue) = parameters.Name switch
            {
                InsertToolName => ("insert", result.Value),
                UpdateToolName => ("update", (object?)(result.AffectedRows ?? 0)),
                _ => ("delete", result.Value),
            };

            return new JsonObject
            {
                ["table"] = tableName,
                ["action"] = action,
                ["result"] = ToJsonNode(resultValue),
            };
        }

        private static PolicyAction ActionOf(string tool) => tool switch
        {
            InsertToolName => PolicyAction.Create,
            UpdateToolName => PolicyAction.Update,
            DeleteToolName => PolicyAction.Delete,
            _ => throw new ToolPromptException($"Unknown write tool '{tool}'."),
        };

        private static MutationIntent BuildInsert(
            string table, IDictionary<string, JsonElement>? args, string? endpoint,
            IDictionary<string, object?> userContext)
        {
            var values = ReadColumnObject(args, "values");
            if (values.Count == 0)
                throw new ToolPromptException("Argument 'values' must contain at least one column value.");
            return new MutationIntent
            {
                Table = table,
                Action = MutationIntentAction.Insert,
                Data = values,
                UserContext = UserContexts.Copy(userContext),
                Endpoint = endpoint,
                OperationId = GetStringArgument(args, OperationIdArgument),
            };
        }

        private static MutationIntent BuildUpdate(
            string table, IDictionary<string, JsonElement>? args, string? endpoint,
            IDictionary<string, object?> userContext, int keyColumnCount)
        {
            var set = ReadColumnObject(args, "set");
            if (set.Count == 0)
                throw new ToolPromptException("Argument 'set' must contain at least one column to change.");
            return new MutationIntent
            {
                Table = table,
                Action = MutationIntentAction.Update,
                Data = set,
                PrimaryKey = ReadPrimaryKey(args, keyColumnCount),
                UserContext = UserContexts.Copy(userContext),
                Endpoint = endpoint,
                OperationId = GetStringArgument(args, OperationIdArgument),
            };
        }

        private static MutationIntent BuildDelete(
            string table, IDictionary<string, JsonElement>? args, string? endpoint,
            IDictionary<string, object?> userContext, int keyColumnCount)
            => new()
            {
                Table = table,
                Action = MutationIntentAction.Delete,
                Data = new Dictionary<string, object?>(),
                PrimaryKey = ReadPrimaryKey(args, keyColumnCount),
                UserContext = UserContexts.Copy(userContext),
                Endpoint = endpoint,
                OperationId = GetStringArgument(args, OperationIdArgument),
            };

        /// <summary>
        /// Reads a required object argument (<c>values</c>/<c>set</c>) into a
        /// case-insensitive column-value map. The pipeline (not the adapter) decides
        /// which columns are writable and pins tenant scope, so this only shapes JSON
        /// into CLR values — it builds no predicate and drops no server-enforced column.
        /// </summary>
        private static Dictionary<string, object?> ReadColumnObject(IDictionary<string, JsonElement>? args, string name)
        {
            var element = GetArgument(args, name)
                ?? throw new ToolPromptException($"Missing required argument '{name}' (a column-value object).");
            if (element.ValueKind != JsonValueKind.Object)
                throw new ToolPromptException($"Argument '{name}' must be an object of column values.");

            var data = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
                data[property.Name] = QueryToolCompiler.ToClrValue(property.Value);
            return data;
        }

        /// <summary>
        /// Parses the positional primary key from the <c>id</c> argument through the shared
        /// arity-aware helper — the resolved table's key column count decides whether
        /// <c>'|'</c> separates values — into the ordered list
        /// <see cref="MutationIntent.PrimaryKey"/> expects. Column coercion is enforced
        /// downstream by the mutation pipeline (composite-key safe).
        /// </summary>
        private static IReadOnlyList<object?> ReadPrimaryKey(
            IDictionary<string, JsonElement>? args, int keyColumnCount)
        {
            var element = GetArgument(args, "id")
                ?? throw new ToolPromptException("Missing required argument 'id' (the row's primary-key value).");
            return ParseKeyValues(element, keyColumnCount);
        }
    }
}
