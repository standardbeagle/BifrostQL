using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Core.Modules.Chat
{
    /// <summary>
    /// The built-in write-gating connector: every <c>chat-connector: plan</c> table
    /// becomes one tool per operation in its <c>chat-plan-operations</c> allow-list
    /// (<c>plan_insert_&lt;table&gt;</c>, <c>plan_update_&lt;table&gt;</c>,
    /// <c>plan_delete_&lt;table&gt;</c>) — a disallowed operation's tool does not
    /// exist in the schema at all.
    ///
    /// THE SECURITY CONTRACT (epic decision D2, no deviations):
    /// <list type="bullet">
    /// <item>A plan tool call NEVER writes. Execution validates the rows and returns
    /// a WRITE PROPOSAL (<see cref="ChatToolResult.ConfirmationRequest"/>) the tool
    /// loop parks on while the transport asks the user.</item>
    /// <item>A confirmed proposal executes through
    /// <see cref="IMutationIntentExecutor.ExecuteBatchAsync"/> under the ORIGINAL
    /// caller's auth context: the full mutation transformer chain (tenant stamp,
    /// policy, validation, audit, encryption) and the in-transaction hooks (history
    /// trail, CDC outbox) apply by construction, and ALL rows commit in ONE
    /// transaction — a veto anywhere writes nothing.</item>
    /// <item>A denied (or timed-out) proposal feeds a declined, non-error tool
    /// result back and the model continues. Nothing is written.</item>
    /// <item>The confirmation id is single-use, cryptographically random, and bound
    /// to the requesting identity and conversation
    /// (<see cref="ChatPlanConfirmationRegistry"/>); it expires with the request.</item>
    /// <item>The card says what the write does: a column the server sets is refused, not
    /// shown, and so is an update or delete of a row the caller cannot read. A row that changes
    /// between the proposal and the approval is reported by the affected count.</item>
    /// </list>
    ///
    /// Input surface: <c>visibility: hidden</c> columns are absent everywhere
    /// (schema, resolution, and error feedback), the columns the database or the server
    /// sets (identity, computed, audit stamps, the tenant column: whatever
    /// <see cref="TableSchemaGenerator.InsertSetColumns"/> and
    /// <see cref="TableSchemaGenerator.UpdateSetColumns"/> leave out) are not writable, and
    /// encrypted columns ARE writable —
    /// the encrypt-on-write transformer handles them like any other write path.
    /// Validation is model-visible first: unknown columns, missing primary keys,
    /// empty or over-cap row sets throw <see cref="ChatToolInputException"/> naming
    /// the valid choices so the model can recover.
    /// </summary>
    public sealed class PlanChatConnector : IChatConnector
    {
        /// <summary>
        /// The tool-name prefix, namespacing plan tools against the explore_/media_
        /// tools of the other connector slices.
        /// </summary>
        public const string ToolNamePrefix = "plan_";

        // One text for "no such row" and "not your row": the model, and whoever steers it, must not
        // learn from a proposal that a row outside the caller's scope exists.
        private const string RowNotFound =
            "No proposal was made: a row it names does not exist or is not visible to the caller. " +
            "Look the rows up and use the primary keys they return.";

        private readonly IQueryIntentExecutor _reads;
        private readonly IMutationIntentExecutor _writes;
        private readonly ChatPlanConfirmationRegistry _confirmations;
        private readonly ChatConnectorOptions _options;
        private readonly ILogger _logger;

        public PlanChatConnector(
            IQueryIntentExecutor reads,
            IMutationIntentExecutor writes,
            ChatPlanConfirmationRegistry confirmations,
            ChatConnectorOptions? options = null,
            ILogger<PlanChatConnector>? logger = null)
        {
            _reads = reads ?? throw new ArgumentNullException(nameof(reads));
            _writes = writes ?? throw new ArgumentNullException(nameof(writes));
            _confirmations = confirmations ?? throw new ArgumentNullException(nameof(confirmations));
            _options = options ?? new ChatConnectorOptions();
            _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<PlanChatConnector>.Instance;
        }

        /// <inheritdoc />
        public int Priority => 120;

        /// <summary>The plan tool name for one allowed operation: <c>plan_&lt;operation&gt;_&lt;GraphQL name&gt;</c>.</summary>
        public static string ToolName(IDbTable table, MutationType operation) =>
            $"{ToolNamePrefix}{OperationToken(operation)}_{table.GraphQlName}";

        private static string OperationToken(MutationType operation) => operation.ToString().ToLowerInvariant();

        /// <inheritdoc />
        public IReadOnlyList<ChatToolDefinition> GetToolDefinitions(IDbModel model, ChatConnectorBinding binding)
        {
            if (binding is null)
                throw new ArgumentNullException(nameof(binding));
            if (!binding.Config.Plan)
                return Array.Empty<ChatToolDefinition>();

            var table = RequireServableTable(binding);
            // Only allow-listed operations generate tools: a disallowed operation is
            // ABSENT from the schema, not present-and-refused.
            return binding.Config.PlanOperations
                .Select(operation => new ChatToolDefinition(
                    ToolName(table, operation),
                    BuildDescription(table, binding.Config, operation),
                    BuildInputSchema(table, operation))
                {
                    RequiresConfirmation = true,
                })
                .ToList();
        }

        /// <inheritdoc />
        public async Task<ChatToolResult> ExecuteAsync(
            string toolName,
            string inputJson,
            string? endpoint,
            IDictionary<string, object?> authContext,
            CancellationToken cancellationToken)
        {
            if (authContext is null)
                throw new ArgumentNullException(nameof(authContext));

            var model = await _reads.GetModelAsync(endpoint, authContext);
            var (binding, operation) = ResolvePlanTool(model, toolName);
            var table = RequireServableTable(binding);
            var rows = ParseRows(table, operation, inputJson ?? "{}");

            // Identity + conversation binding BEFORE registering anything: a transport
            // that cannot bind them cannot host plan tools (configuration fault).
            var identityKey = ChatPlanConfirmationRegistry.RequireIdentityKey(
                authContext, TenantFilterTransformer.ResolveTenantContextKey(model));
            var conversationKey = ChatPlanConfirmationRegistry.RequireConversationKey(authContext);

            if (operation is MutationType.Update or MutationType.Delete)
                await RequireVisibleRowsAsync(table, rows, endpoint, authContext, cancellationToken);

            var pending = _confirmations.Register(
                identityKey, conversationKey, _options.PlanConfirmationTimeout, cancellationToken);
            var summary = BuildSummary(table, operation, rows.Count);

            // NO write happened and none will until the user approves: the tool loop
            // parks on ResolveAsync between provider turns (the current turn's stream
            // is already terminal when tools execute, so no HTTP request is held open).
            return new ChatToolResult
            {
                TextPayload = new JsonObject
                {
                    ["status"] = "pending-confirmation",
                    ["confirmationId"] = pending.ConfirmationId,
                    ["summary"] = summary,
                }.ToJsonString(),
                ConfirmationRequest = new ChatToolConfirmationRequest
                {
                    ConfirmationId = pending.ConfirmationId,
                    Table = table.GraphQlName,
                    Operation = OperationToken(operation),
                    Rows = rows.Select(r => (IReadOnlyDictionary<string, object?>)r.Display).ToList(),
                    Summary = summary,
                    ResolveAsync = ct => ResolveProposalAsync(
                        toolName, table, operation, rows, endpoint, authContext, pending, ct),
                },
            };
        }

        /// <summary>
        /// Refuses a proposal whose rows the caller cannot read, one read per row through the
        /// caller's own filters, and one that names a row twice (the batch would keep only the last
        /// change of it). A row that goes away after this check shows in the affected count.
        /// </summary>
        private async Task RequireVisibleRowsAsync(
            IDbTable table, IReadOnlyList<ProposedRow> rows, string? endpoint,
            IDictionary<string, object?> authContext, CancellationToken cancellationToken)
        {
            var keys = KeyColumns(table);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var query = new GqlObjectQuery
                {
                    DbTable = table,
                    SchemaName = table.TableSchema,
                    TableName = table.DbName,
                    GraphQlName = table.GraphQlName,
                    Path = table.GraphQlName,
                    Filter = new TableFilter
                    {
                        FilterType = FilterType.And,
                        And = keys.Select(k => TableFilterFactory.Equals(table, k.ColumnName, row.Data[k.ColumnName])).ToList(),
                    },
                    Limit = 1,
                };
                foreach (var key in keys)
                    query.ScalarColumns.Add(new GqlObjectColumn(key.DbName, key.GraphQlName));

                IReadOnlyDictionary<string, object?>? found;
                try
                {
                    var result = await _reads.ExecuteAsync(new QueryIntent
                    {
                        Query = query,
                        UserContext = authContext,
                        Endpoint = endpoint,
                    }, cancellationToken).ConfigureAwait(false);
                    found = result.Rows.FirstOrDefault();
                }
                catch (BifrostExecutionError denied) when (denied.ErrorCode == BifrostExecutionError.AccessDeniedCode)
                {
                    found = null;
                }
                if (found is null)
                    throw new ChatToolInputException(RowNotFound);

                // The key as the database spells it: the model may write 1 and "1" for one row.
                var identity = JsonSerializer.Serialize(keys.Select(k => Convert.ToString(
                    found.GetValueOrDefault(k.GraphQlName) ?? row.Data[k.ColumnName],
                    System.Globalization.CultureInfo.InvariantCulture)));
                if (!seen.Add(identity))
                    throw new ChatToolInputException(
                        "No proposal was made: it names the same row twice. Name each row once, with all of its changes.");
            }
        }

        // ---- proposal resolution (the ONLY path that writes) -------------------------

        private async Task<ChatToolConfirmationOutcome> ResolveProposalAsync(
            string toolName,
            IDbTable table,
            MutationType operation,
            IReadOnlyList<ProposedRow> rows,
            string? endpoint,
            IDictionary<string, object?> authContext,
            PendingPlanConfirmation pending,
            CancellationToken cancellationToken)
        {
            // Park. The decision task resolves on confirm/deny, denies itself on
            // timeout, and cancels with the request (teardown propagates: no write,
            // no result, the id is already dead).
            var decision = await pending.Decision.WaitAsync(cancellationToken).ConfigureAwait(false);

            if (!decision.Approved)
            {
                // Declined is NOT an error: the model reads the outcome and continues
                // (e.g. revises the proposal per the user's reason).
                var declined = new JsonObject
                {
                    ["approved"] = false,
                    ["reason"] = decision.Reason ?? "The user declined the proposal.",
                };
                return new ChatToolConfirmationOutcome(false, decision.Reason,
                    new ChatToolResult { TextPayload = declined.ToJsonString() });
            }

            try
            {
                // One transaction for ALL rows through the batch intent seam: the full
                // transformer chain and hooks run per row, and a veto on ANY row rolls
                // back the whole proposal — no partial batch.
                var result = await _writes.ExecuteBatchAsync(new MutationBatchIntent
                {
                    Table = MutationIntent.TableNameOf(table),
                    Actions = rows
                        .Select(r => new MutationBatchAction(ToIntentAction(operation), r.Data))
                        .ToList(),
                    UserContext = authContext,
                    Endpoint = endpoint,
                }, cancellationToken).ConfigureAwait(false);

                var approved = new JsonObject
                {
                    ["approved"] = true,
                    ["affected"] = result.TotalAffected,
                };
                if (result.TotalAffected < rows.Count)
                {
                    approved["proposed"] = rows.Count;
                    approved["note"] =
                        $"{result.TotalAffected} of {rows.Count} proposed rows were affected; the rest changed or " +
                        "went away after the proposal. Tell the user.";
                }
                return new ChatToolConfirmationOutcome(true, decision.Reason,
                    new ChatToolResult { TextPayload = approved.ToJsonString() })
                {
                    AffectedRows = result.TotalAffected,
                };
            }
            catch (BifrostExecutionError queued) when (queued.ErrorCode == ApprovalInterceptMutationHook.PendingApprovalCode)
            {
                // The table's own approval gate took the rows: they are stored as pending changes,
                // so this is neither a write nor a failure.
                var waiting = new JsonObject
                {
                    ["approved"] = true,
                    ["affected"] = 0,
                    ["proposed"] = rows.Count,
                    ["note"] =
                        "The change is recorded and waits for a second approval by an authorized approver; no row " +
                        "has changed yet. Do not propose it again. Tell the user.",
                };
                return new ChatToolConfirmationOutcome(true, decision.Reason,
                    new ChatToolResult { TextPayload = waiting.ToJsonString() })
                {
                    AffectedRows = 0,
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A transformer veto (or any execution failure) after approval: the
                // batch transaction rolled back — ZERO rows landed — and the model
                // sees a SANITIZED is_error result (raw pipeline messages can carry
                // server-side detail; the full exception stays in the server log).
                _logger.LogError(ex,
                    "Plan tool {ToolName} confirmed write was rejected; nothing was written and a sanitized " +
                    "error was fed back to the model.", toolName);
                return new ChatToolConfirmationOutcome(true, decision.Reason, new ChatToolResult
                {
                    TextPayload = $"Tool '{toolName}' failed: {ex.GetType().Name}. " +
                        "The approved write was rejected by the server and NO rows were written.",
                    IsError = true,
                })
                {
                    AffectedRows = 0,
                };
            }
        }

        private static MutationIntentAction ToIntentAction(MutationType operation) => operation switch
        {
            MutationType.Insert => MutationIntentAction.Insert,
            MutationType.Update => MutationIntentAction.Update,
            MutationType.Delete => MutationIntentAction.Delete,
            _ => throw new InvalidOperationException($"Unsupported plan operation '{operation}'."),
        };

        // ---- binding rules (fail-fast configuration faults) --------------------------

        // ModelConfigValidator reports these at model load; re-asserting keeps the
        // connector safe against models built without validation.
        private static IDbTable RequireServableTable(ChatConnectorBinding binding)
        {
            var table = binding.Table;
            if (!table.KeyColumns.Any())
                throw new InvalidOperationException(
                    $"The plan connector table {table.TableSchema}.{table.DbName} has no primary-key column; " +
                    "plan updates and deletes cannot address rows.");
            if (table.KeyColumns.Any(IsHidden))
                throw new InvalidOperationException(
                    $"The plan connector table {table.TableSchema}.{table.DbName} hides a primary-key column " +
                    $"({MetadataKeys.Ui.Visibility}: {MetadataKeys.Ui.Hidden}); plan tools cannot address rows " +
                    "without naming the key.");
            return table;
        }

        private static bool IsHidden(ColumnDto column) =>
            column.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden);

        // ---- column surfaces ----------------------------------------------------------

        /// <summary>
        /// Columns a proposal may set: the ones the mutation pipeline stores as sent. Encrypted
        /// columns stay (encrypt-on-write handles them).
        /// </summary>
        private static IEnumerable<ColumnDto> SetColumns(IDbTable table, MutationType operation) =>
            operation == MutationType.Insert
                ? TableSchemaGenerator.InsertSetColumns(table)
                : TableSchemaGenerator.UpdateSetColumns(table);

        private static List<ColumnDto> KeyColumns(IDbTable table) => table.KeyColumns.ToList();

        // ---- tool definitions -----------------------------------------------------------

        private string BuildDescription(IDbTable table, ChatConnectorConfig config, MutationType operation)
        {
            var qualified = $"{table.TableSchema}.{table.DbName}";
            var action = operation switch
            {
                MutationType.Insert =>
                    $"Call this when the user wants NEW rows added to {table.GraphQlName} (table {qualified}).",
                MutationType.Update =>
                    $"Call this when the user wants EXISTING rows of {table.GraphQlName} (table {qualified}) " +
                    "changed; each row names its primary key plus only the columns to change.",
                _ =>
                    $"Call this when the user wants rows REMOVED from {table.GraphQlName} (table {qualified}); " +
                    "each row names only the primary key of one row to delete.",
            };
            var description =
                $"{action} This does NOT write anything: it creates a write proposal the user must approve, " +
                "and the tool result reports whether it was approved (and applied) or declined. " +
                $"Propose at most {_options.PlanRowCap} rows per call.";
            return ConnectorQuerySchema.ToolDescription(description, table, config);
        }

        private string BuildInputSchema(IDbTable table, MutationType operation)
        {
            var (columns, required) = operation switch
            {
                MutationType.Insert => (SetColumns(table, operation).ToList(), new List<ColumnDto>()),
                MutationType.Update => (KeyColumns(table).Concat(SetColumns(table, operation)).ToList(), KeyColumns(table)),
                _ => (KeyColumns(table), KeyColumns(table)),
            };

            var rowProperties = new JsonObject();
            foreach (var column in columns)
                rowProperties[column.GraphQlName] = ConnectorQuerySchema.Described(
                    ConnectorQuerySchema.ValueSchema(ConnectorQuerySchema.Classify(column)), column);

            var rowSchema = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["properties"] = rowProperties,
            };
            if (required.Count > 0)
                rowSchema["required"] = new JsonArray(required.Select(c => (JsonNode)c.GraphQlName).ToArray());

            var schema = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["properties"] = new JsonObject
                {
                    ["rows"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = rowSchema,
                        ["minItems"] = 1,
                        ["maxItems"] = _options.PlanRowCap,
                    },
                },
                ["required"] = new JsonArray("rows"),
            };
            return schema.ToJsonString();
        }

        // ---- input validation (the model is an untrusted caller) ----------------------

        /// <summary>One validated row: display keys are GraphQL names, execution keys are DB column names.</summary>
        private sealed record ProposedRow(
            Dictionary<string, object?> Display, Dictionary<string, object?> Data);

        private static (ChatConnectorBinding Binding, MutationType Operation) ResolvePlanTool(
            IDbModel model, string toolName)
        {
            foreach (var binding in ChatConnectorConfig.FromModel(model))
            {
                if (!binding.Config.Plan)
                    continue;
                // Only ALLOWED operations resolve: the tool for a disallowed operation
                // does not exist, so calling it is an unknown tool, not a refusal.
                foreach (var operation in binding.Config.PlanOperations)
                {
                    if (ToolName(binding.Table, operation) == toolName)
                        return (binding, operation);
                }
            }
            throw new ChatToolInputException(
                $"Unknown plan tool '{toolName}'; no plan-connector table generates it.");
        }

        private IReadOnlyList<ProposedRow> ParseRows(IDbTable table, MutationType operation, string inputJson)
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(inputJson);
            }
            catch (JsonException ex)
            {
                throw new ChatToolInputException("Tool input must be a JSON object.", ex);
            }

            using (document)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new ChatToolInputException("Tool input must be a JSON object.");

                JsonElement? rowsElement = null;
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (property.Name == "rows")
                        rowsElement = property.Value;
                    else
                        throw new ChatToolInputException(
                            $"Unknown argument '{property.Name}'. The only valid argument is 'rows'.");
                }

                if (rowsElement is not { ValueKind: JsonValueKind.Array } rowsArray
                    || rowsArray.GetArrayLength() == 0)
                    throw new ChatToolInputException("'rows' must be a non-empty array of row objects.");
                if (rowsArray.GetArrayLength() > _options.PlanRowCap)
                    throw new ChatToolInputException(
                        $"'rows' proposes {rowsArray.GetArrayLength()} rows; a plan proposal is capped at " +
                        $"{_options.PlanRowCap} rows per call. Split the work into smaller proposals.");

                var rows = new List<ProposedRow>();
                foreach (var element in rowsArray.EnumerateArray())
                    rows.Add(ParseRow(table, operation, element));
                return rows;
            }
        }

        private static ProposedRow ParseRow(IDbTable table, MutationType operation, JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new ChatToolInputException("Each entry of 'rows' must be a row object.");

            var display = new Dictionary<string, object?>(StringComparer.Ordinal);
            var data = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                // Hidden columns resolve exactly like nonexistent ones, and the
                // valid-columns feedback discloses only visible names.
                var column = ConnectorQuerySchema.ResolveColumn(
                    table, property.Name, "rows", ConnectorQuerySchema.VisibleColumns(table));
                GuardColumnForOperation(table, operation, column);
                var value = RowValue(column, property.Value);
                display[column.GraphQlName] = value;
                data[column.ColumnName] = value;
            }

            RequireRowShape(table, operation, data);
            return new ProposedRow(display, data);
        }

        private static void GuardColumnForOperation(IDbTable table, MutationType operation, ColumnDto column)
        {
            if (operation == MutationType.Delete)
            {
                if (!column.IsPrimaryKey)
                    throw new ChatToolInputException(
                        $"Column '{column.GraphQlName}' is not valid in a delete row; name only the primary key " +
                        $"column(s): {KeyColumnNames(table)}.");
                return;
            }

            // A primary key in an update row ADDRESSES the row (identity keys
            // included); everywhere else only a column the pipeline stores as sent is
            // writable: the card must not show a value the server replaces.
            if (operation == MutationType.Update && column.IsPrimaryKey)
                return;

            if (SetColumns(table, operation).Contains(column))
                return;
            var refusal = ReadOnlyColumnWriteRefusal.Message(column.GraphQlName, table.GraphQlName);
            if (column.IsIdentity || column.IsComputed)
                refusal += " The database generates its value.";
            else if (TableSchemaGenerator.IsServerStamped(table, column))
                refusal += " The server sets its value.";
            throw new ChatToolInputException(refusal);
        }

        private static void RequireRowShape(
            IDbTable table, MutationType operation, Dictionary<string, object?> data)
        {
            if (data.Count == 0)
                throw new ChatToolInputException("A row object must name at least one column.");

            if (operation is MutationType.Update or MutationType.Delete)
            {
                var missing = table.KeyColumns.Where(k => !data.ContainsKey(k.ColumnName)).ToList();
                if (missing.Count > 0)
                    throw new ChatToolInputException(
                        $"Each {OperationToken(operation)} row must include the primary key column(s): " +
                        $"{KeyColumnNames(table)}.");
            }

            if (operation == MutationType.Update
                && table.KeyColumns.Count() == data.Count)
                throw new ChatToolInputException(
                    "An update row names only the primary key; include at least one column to change.");
        }

        private static string KeyColumnNames(IDbTable table) =>
            string.Join(", ", table.KeyColumns.Select(c => c.GraphQlName));

        internal static object? RowValue(ColumnDto column, JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => NumberValue(column, value),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => throw new ChatToolInputException(
                $"The value for column '{column.GraphQlName}' must be a JSON scalar (string, number, boolean, or null)."),
        };

        /// <summary>
        /// An exact-numeric column decodes through decimal: a double round-trip changed
        /// 12345678901234.57 between the confirmation the user approved and the committed row.
        /// Other columns keep the int64-then-double decode.
        /// </summary>
        private static object NumberValue(ColumnDto column, JsonElement value)
        {
            if (value.TryGetInt64(out var integer))
                return integer;
            if (ColumnDto.IsExactNumeric(column.DataType))
                return value.TryGetDecimal(out var exact)
                    ? exact
                    : throw new ChatToolInputException(
                        $"The value for column '{column.GraphQlName}' is outside the column's decimal range.");
            return value.GetDouble();
        }

        private static string BuildSummary(IDbTable table, MutationType operation, int rowCount)
        {
            var rows = rowCount == 1 ? "1 row" : $"{rowCount} rows";
            return operation switch
            {
                MutationType.Insert => $"insert {rows} into {table.TableSchema}.{table.DbName}",
                MutationType.Update => $"update {rows} in {table.TableSchema}.{table.DbName}",
                _ => $"delete {rows} from {table.TableSchema}.{table.DbName}",
            };
        }
    }
}
