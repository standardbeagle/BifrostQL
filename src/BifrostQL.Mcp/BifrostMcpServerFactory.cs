using System.Text.Json;
using System.Text.Json.Nodes;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace BifrostQL.Mcp
{
    /// <summary>
    /// Builds the <see cref="McpServerOptions"/> for a BifrostQL MCP server:
    /// two read-only schema tools plus schema resources, all backed by the
    /// endpoint's cached <see cref="Core.Model.IDbModel"/> resolved through
    /// <see cref="IQueryIntentExecutor.GetModelAsync(string?, IDictionary{string, object?}?)"/> — never a private model
    /// loader, so the MCP surface always sees exactly the model the query
    /// pipeline executes against.
    ///
    /// <para><b>Tools</b> (all <c>readOnlyHint</c>, with output schemas and
    /// structured content):</para>
    /// <list type="bullet">
    /// <item><c>bifrost_schema_overview</c> — dense curated map of the database:
    /// tables, keys, relationship edges, behavior notes.</item>
    /// <item><c>bifrost_describe_table</c> — one table in depth: columns, keys,
    /// foreign keys both directions, behavior notes. Unknown table names return a
    /// prompt-style error with a nearest-name suggestion and the table list.</item>
    /// </list>
    ///
    /// <para><b>Resources</b>: <c>bifrost://schema/overview</c> (full-detail
    /// overview) and <c>bifrost://schema/{table}</c> per table, serving the same
    /// JSON payloads as the tools.</para>
    /// </summary>
    public static class BifrostMcpServerFactory
    {
        internal const string ServerName = "BifrostQL";
        internal const string SchemaOverviewToolName = "bifrost_schema_overview";
        internal const string DescribeTableToolName = "bifrost_describe_table";
        internal const string OverviewResourceUri = "bifrost://schema/overview";
        internal const string TableResourceUriPrefix = "bifrost://schema/";
        private const string JsonMimeType = "application/json";

        private static readonly JsonElement SchemaOverviewInputSchema = ParseSchema(
            """
            {
              "type": "object",
              "properties": {
                "detail": {
                  "type": "string",
                  "enum": ["summary", "full"],
                  "default": "summary",
                  "description": "summary = tables, keys, relationships, behavior notes; full = additionally inlines a condensed column list per table."
                }
              },
              "additionalProperties": false
            }
            """);

        private static readonly JsonElement SchemaOverviewOutputSchema = ParseSchema(
            """
            {
              "type": "object",
              "properties": {
                "detail": { "type": "string", "enum": ["summary", "full"] },
                "tableCount": { "type": "integer" },
                "tables": {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "properties": {
                      "name": { "type": "string" },
                      "schema": { "type": "string" },
                      "primaryKey": { "type": "array", "items": { "type": "string" } },
                      "columnCount": { "type": "integer" },
                      "references": { "type": "array", "items": { "type": "string" }, "description": "Outgoing foreign keys as 'fkColumn -> table.column' edges." },
                      "referencedBy": { "type": "array", "items": { "type": "string" }, "description": "Incoming foreign keys as 'table.fkColumn -> column' edges." },
                      "notes": { "type": "array", "items": { "type": "string" } },
                      "columns": { "type": "array", "items": { "type": "string" }, "description": "Only present with detail=full: condensed 'name: type markers' strings." }
                    },
                    "required": ["name", "schema", "primaryKey", "columnCount", "references", "referencedBy", "notes"]
                  }
                }
              },
              "required": ["detail", "tableCount", "tables"]
            }
            """);

        private static readonly JsonElement DescribeTableInputSchema = ParseSchema(
            """
            {
              "type": "object",
              "properties": {
                "table": {
                  "type": "string",
                  "description": "Database table name exactly as listed by bifrost_schema_overview. Qualify it as schema.name when two schemas define a table with that name."
                }
              },
              "required": ["table"],
              "additionalProperties": false
            }
            """);

        private static readonly JsonElement DescribeTableOutputSchema = ParseSchema(
            """
            {
              "type": "object",
              "properties": {
                "table": { "type": "string" },
                "schema": { "type": "string" },
                "primaryKey": { "type": "array", "items": { "type": "string" } },
                "columns": {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "properties": {
                      "name": { "type": "string" },
                      "type": { "type": "string" },
                      "nullable": { "type": "boolean" },
                      "primaryKey": { "type": "boolean" },
                      "identity": { "type": "boolean" },
                      "unique": { "type": "boolean" }
                    },
                    "required": ["name", "type", "nullable", "primaryKey", "identity", "unique"]
                  }
                },
                "foreignKeysOut": {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "properties": {
                      "columns": { "type": "array", "items": { "type": "string" } },
                      "referencesTable": { "type": "string" },
                      "referencesColumns": { "type": "array", "items": { "type": "string" } }
                    },
                    "required": ["columns", "referencesTable", "referencesColumns"]
                  }
                },
                "foreignKeysIn": {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "properties": {
                      "table": { "type": "string" },
                      "columns": { "type": "array", "items": { "type": "string" } },
                      "referencesColumns": { "type": "array", "items": { "type": "string" } }
                    },
                    "required": ["table", "columns", "referencesColumns"]
                  }
                },
                "behaviorNotes": { "type": "array", "items": { "type": "string" } }
              },
              "required": ["table", "schema", "primaryKey", "columns", "foreignKeysOut", "foreignKeysIn", "behaviorNotes"]
            }
            """);

        /// <summary>
        /// Creates the server options for one BifrostQL endpoint. <paramref name="endpoint"/>
        /// is the registered GraphQL endpoint path; null selects the single registered
        /// endpoint and an unknown path fails fast on first use (no fallback).
        /// <paramref name="userContextProvider"/> supplies the caller identity
        /// (tenant id, roles, …) applied to every row-reading intent. Omitting it
        /// falls back to an EMPTY context, which is NOT a refusal: an empty context
        /// only gates tables that declare tenant metadata, leaving every other table
        /// readable by a caller who presented nothing. Both shipped front doors pass
        /// a provider that refuses when no principal is established
        /// (<see cref="BifrostMcpAdapter"/>, <c>AddBifrostMcpHttp</c>); an embedding
        /// host calling this directly must supply one too, or declare
        /// <c>McpAuthMode.AnonymousDev</c> deliberately.
        /// <paramref name="userContextProviderAsync"/> is the same seam for a provider that
        /// does I/O to resolve identity (a token exchange): it is awaited on the call's
        /// cancellation token. Supply at most one of the two providers.
        /// <paramref name="beforeRequestAsync"/> is the per-request identity seam: when
        /// supplied it runs at the start of EVERY handler (inside the error funnel) so a
        /// transport that can re-derive identity per request — the HTTP one — does so
        /// before any handler reads it, and can fail the request closed. A transport with
        /// one caller for the process (stdio) supplies none.
        /// </summary>
        public static McpServerOptions CreateServerOptions(
            IQueryIntentExecutor executor,
            string? endpoint = null,
            Func<IDictionary<string, object?>>? userContextProvider = null,
            IMutationIntentExecutor? mutationExecutor = null,
            bool enableWrites = false,
            McpToolPolicyOptions? toolPolicy = null,
            ILogger? logger = null,
            DeclarativeToolDocument? declarativeTools = null,
            Func<CancellationToken, ValueTask>? beforeRequestAsync = null,
            Func<CancellationToken, ValueTask<IDictionary<string, object?>>>? userContextProviderAsync = null)
            => Create(executor, endpoint, userContextProvider, mutationExecutor, enableWrites, toolPolicy, logger,
                declarativeTools, beforeRequestAsync, userContextProviderAsync, warnOverBudget: true);

        /// <summary>
        /// The options for one HTTP request (the transport is stateless). The mount already warned
        /// about the tool budget at host start, so a request does not repeat it.
        /// </summary>
        internal static McpServerOptions CreateRequestOptions(
            IQueryIntentExecutor executor, string? endpoint, Func<IDictionary<string, object?>> userContextProvider,
            IMutationIntentExecutor? mutationExecutor, McpAuthOptions authOptions, ILogger logger,
            DeclarativeToolDocument? declarativeTools, Func<CancellationToken, ValueTask> beforeRequestAsync)
            => Create(executor, endpoint, userContextProvider, mutationExecutor, authOptions.EnableWrites,
                authOptions.ToolPolicy, logger, declarativeTools, beforeRequestAsync,
                userContextProviderAsync: null, warnOverBudget: false);

        private static McpServerOptions Create(
            IQueryIntentExecutor executor, string? endpoint, Func<IDictionary<string, object?>>? userContextProvider,
            IMutationIntentExecutor? mutationExecutor, bool enableWrites, McpToolPolicyOptions? toolPolicy,
            ILogger? logger, DeclarativeToolDocument? declarativeTools,
            Func<CancellationToken, ValueTask>? beforeRequestAsync,
            Func<CancellationToken, ValueTask<IDictionary<string, object?>>>? userContextProviderAsync,
            bool warnOverBudget)
        {
            if (executor is null) throw new ArgumentNullException(nameof(executor));
            if (userContextProvider is not null && userContextProviderAsync is not null)
                throw new ArgumentException(
                    "Supply either userContextProvider or userContextProviderAsync, not both.",
                    nameof(userContextProviderAsync));
            // Reject name collisions/duplicates before publishing any surface so a
            // declarative tool can never shadow a built-in or another declarative tool.
            ValidateDeclarativeToolNames(declarativeTools);
            var contextProvider = userContextProviderAsync
                ?? (userContextProvider is { } syncProvider
                    ? _ => ValueTask.FromResult(syncProvider())
                    : _ => ValueTask.FromResult<IDictionary<string, object?>>(new Dictionary<string, object?>()));
            var policy = toolPolicy ?? new McpToolPolicyOptions();

            // The write surface is OFF by construction: it only lists (and only
            // dispatches) the write tools when a deployment has both supplied a
            // mutation executor AND opted in. A disabled surface builds zero intent
            // and cannot be probed for behavior (protocol-adapter-security invariant 7).
            var writesActive = enableWrites && mutationExecutor is not null;

            // Enforce the tool-budget guardrail against the FULL declared surface (before any
            // per-identity filtering narrows it): warn past the configured threshold, fail load
            // past the hard cap. Declarative tools count against the same budget as built-ins.
            // Both thresholds are options, not constants baked in here.
            var declaredTools = BuildTools(writesActive);
            // Declared read tools always count; declared write tools only count against
            // the budget when the write surface is active (otherwise they are not listed).
            var declarativeCount = declarativeTools is null ? 0
                : declarativeTools.Tools.Count(tool => !tool.IsMutation)
                  + (writesActive ? declarativeTools.Tools.Count(tool => tool.IsMutation) : 0);
            EnforceToolBudget(declaredTools.Count + declarativeCount, policy.Budget, warnOverBudget ? logger : null);

            // Per-identity tool filtering (fail-closed). Built once from the policy so tools/list and
            // tools/call agree: a role-gated tool hidden from a caller's list is also refused by name.
            var gate = McpToolAccessGate.From(policy, declarativeTools);

            return new McpServerOptions
            {
                ServerInfo = new Implementation
                {
                    Name = ServerName,
                    Version = typeof(BifrostMcpServerFactory).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
                },
                ServerInstructions =
                    "BifrostQL exposes a SQL database. Start with bifrost_schema_overview to map the schema, " +
                    "then bifrost_describe_table for column-level detail. Read rows with bifrost_query " +
                    "(structured filter + cursor pagination) and fetch one row with its related parent/child " +
                    "context via bifrost_row_context. Compute grouped counts and numeric sums/averages with " +
                    "bifrost_aggregate, and locate rows by text across tables with bifrost_search. " +
                    "Behavior notes describe server-enforced semantics " +
                    "(tenant scoping, hidden soft-deleted rows) that apply to all data access.",
                Capabilities = new ServerCapabilities
                {
                    Tools = new ToolsCapability(),
                    Resources = new ResourcesCapability(),
                },
                Handlers = new McpServerHandlers
                {
                    ListToolsHandler = (_, ct) => MapProtocolConditionsAsync(logger: logger, operation: async () =>
                    {
                        if (beforeRequestAsync is not null) await beforeRequestAsync(ct);
                        var tools = await BuildListedToolsAsync(executor, endpoint, contextProvider, declaredTools, declarativeTools, writesActive, ct);
                        return new ListToolsResult
                        {
                            Tools = gate.GatesAnything
                                ? gate.Filter(tools, await ResolveRolesAsync(contextProvider, ct))
                                : tools,
                        };
                    }),
                    CallToolHandler = (request, ct) => CallToolAsync(
                        executor, mutationExecutor, writesActive, gate, endpoint, contextProvider, declarativeTools,
                        beforeRequestAsync, logger, request.Params, ct),
                    ListResourcesHandler = (_, ct) => MapProtocolConditionsAsync(logger: logger, operation: async () =>
                    {
                        if (beforeRequestAsync is not null) await beforeRequestAsync(ct);
                        return await ListResourcesAsync(executor, endpoint, contextProvider, ct);
                    }),
                    ReadResourceHandler = (request, ct) => MapProtocolConditionsAsync(logger: logger, operation: async () =>
                    {
                        if (beforeRequestAsync is not null) await beforeRequestAsync(ct);
                        return await ReadResourceAsync(executor, endpoint, contextProvider, request.Params, ct);
                    }),
                },
            };
        }

        private static List<Tool> BuildTools(bool writesActive)
        {
            var tools = BuildReadTools();
            if (writesActive)
                tools.AddRange(WriteTools.ToolDefinitions());
            return tools;
        }

        /// <summary>
        /// Rejects a declarative document whose tool names collide with a built-in
        /// (read or write) tool or with each other. Runs before any surface is
        /// published so tools/list and tools/call can never be ambiguous.
        /// </summary>
        private static void ValidateDeclarativeToolNames(DeclarativeToolDocument? document)
        {
            if (document is null) return;
            var reserved = new HashSet<string>(StringComparer.Ordinal)
            {
                SchemaOverviewToolName, DescribeTableToolName,
                DataTools.QueryToolName, DataTools.RowContextToolName,
                AggregateTools.ToolName, SearchTools.ToolName,
                WriteTools.InsertToolName, WriteTools.UpdateToolName, WriteTools.DeleteToolName,
            };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tool in document.Tools)
            {
                if (reserved.Contains(tool.Name))
                    throw new InvalidOperationException($"Declarative MCP tool '{tool.Name}' conflicts with a built-in tool name.");
                if (!seen.Add(tool.Name))
                    throw new InvalidOperationException($"Declarative MCP tool name '{tool.Name}' is declared more than once.");
            }
        }

        /// <summary>
        /// Builds the full listed tool surface: the always-declared built-in tools
        /// plus any declarative tools, whose surfaces are built from the
        /// endpoint's cached model (a tool that does not compile against it is
        /// withheld). Per-identity gating is applied by the caller.
        /// </summary>
        private static async ValueTask<List<Tool>> BuildListedToolsAsync(
            IQueryIntentExecutor executor, string? endpoint,
            Func<CancellationToken, ValueTask<IDictionary<string, object?>>> userContextProvider,
            List<Tool> declaredTools, DeclarativeToolDocument? declarativeTools, bool writesActive,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (declarativeTools is null || declarativeTools.Tools.Count == 0)
                return declaredTools;

            var tools = new List<Tool>(declaredTools);
            // The caller's profile model: a declarative tool its profile breaks is withheld from its list.
            var model = await executor.GetModelAsync(endpoint, await userContextProvider(cancellationToken));
            foreach (var definition in declarativeTools.Tools)
            {
                // A tool the current model breaks (loaded after a reset, which no startup or reload
                // check saw) is withheld, not allowed to fail the list for every other tool.
                if (!DeclarativeToolAvailability.IsAvailable(definition, model))
                    continue;
                if (definition.IsMutation)
                {
                    // Declared write tools are listed ONLY when the write surface is active,
                    // so a disabled deployment never advertises a write tool at all.
                    if (writesActive)
                        tools.Add(DeclarativeMutationTool.BuildTool(definition));
                    continue;
                }
                tools.Add(DeclarativeToolSurface.BuildTool(definition, model));
            }
            return tools;
        }

        /// <summary>
        /// Applies the tool-budget guardrail to <paramref name="declaredCount"/>: throws a precise
        /// load-time error past the hard cap (naming the count, cap, and warn threshold) and logs a
        /// consolidation warning past the warn threshold. Neither threshold is a baked-in constant —
        /// both come from <paramref name="budget"/>.
        /// </summary>
        private static void EnforceToolBudget(int declaredCount, McpToolBudgetOptions budget, ILogger? logger)
        {
            if (declaredCount > budget.HardCap)
                throw new InvalidOperationException(
                    $"MCP tool surface declares {declaredCount} tools, exceeding the hard cap of {budget.HardCap} " +
                    $"(warn threshold {budget.WarnThreshold}). Consolidate related operations into fewer, richer " +
                    "tools, or raise McpToolBudgetOptions.HardCap deliberately.");

            if (declaredCount > budget.WarnThreshold)
                logger?.LogWarning(
                    "MCP tool surface declares {DeclaredToolCount} tools, over the warn threshold of {WarnThreshold} " +
                    "(hard cap {HardCap}). Prefer consolidating related operations into fewer, richer tools.",
                    declaredCount, budget.WarnThreshold, budget.HardCap);
        }

        /// <summary>
        /// Resolves the caller's roles for tool gating from the SAME user context every data path uses —
        /// projected by <see cref="IBifrostAuthContextFactory"/> and read through
        /// <see cref="PolicyIdentity.ExtractRoles"/> (no bespoke claim reading here). A token from an
        /// unmapped OIDC issuer, or with two values for a claim that holds one, fails closed to no
        /// roles, so every role-gated tool stays hidden.
        /// </summary>
        /// <summary>
        /// Narrows a user-context provider to ONE resolution per tool call. A single call can ask
        /// for identity several times — the role gate, then the tool itself, then the visibility
        /// projection — and on the stdio transport each ask re-ran the configured
        /// <see cref="IMcpCredentialStore"/> exchange (real IdP network I/O, awaited on the
        /// provider seam). One call is one caller, so resolving once is the right
        /// answer as well as the cheap one.
        ///
        /// <para>The memo is scoped to the CALL and never outlives it, deliberately: a session-wide
        /// cache would keep serving a revoked or expired credential until disconnect — the
        /// fail-open the HTTP transport's per-request identity exists to prevent. A failed
        /// resolution is not memoized either, so a refusal is re-derived rather than pinned.</para>
        /// </summary>
        private static Func<CancellationToken, ValueTask<IDictionary<string, object?>>> OncePerCall(
            Func<CancellationToken, ValueTask<IDictionary<string, object?>>> userContextProvider)
        {
            IDictionary<string, object?>? resolved = null;
            return async cancellationToken =>
                resolved ??= await userContextProvider(cancellationToken).ConfigureAwait(false);
        }

        private static async ValueTask<IReadOnlyCollection<string>> ResolveRolesAsync(
            Func<CancellationToken, ValueTask<IDictionary<string, object?>>> userContextProvider, CancellationToken cancellationToken)
        {
            try
            {
                return PolicyIdentity.ExtractRoles(await userContextProvider(cancellationToken).ConfigureAwait(false));
            }
            catch (Exception e) when (IsIdentityRefusal(e))
            {
                return Array.Empty<string>();
            }
        }

        private static List<Tool> BuildReadTools() =>
        [
            new Tool
            {
                Name = SchemaOverviewToolName,
                Title = "Database schema overview",
                Description =
                    "Curated map of the entire database: every table with its primary key, foreign-key " +
                    "relationship edges (both directions), and behavior notes. Row counts and sample values " +
                    "are not included. Use detail=full to inline condensed per-table column lists.",
                InputSchema = SchemaOverviewInputSchema,
                OutputSchema = SchemaOverviewOutputSchema,
                Annotations = new ToolAnnotations { ReadOnlyHint = true, IdempotentHint = true },
            },
            new Tool
            {
                Name = DescribeTableToolName,
                Title = "Describe one table",
                Description =
                    "Column-level detail for one table: columns with types and nullability, primary key, " +
                    "foreign keys in both directions, and behavior notes for server-enforced semantics " +
                    "(tenant scoping, soft-delete hiding). Sample values are not included.",
                InputSchema = DescribeTableInputSchema,
                OutputSchema = DescribeTableOutputSchema,
                Annotations = new ToolAnnotations { ReadOnlyHint = true, IdempotentHint = true },
            },
            DataTools.QueryToolDefinition(),
            DataTools.RowContextToolDefinition(),
            AggregateTools.ToolDefinition(),
            SearchTools.ToolDefinition(),
        ];

        /// <summary>
        /// THE error funnel for <c>tools/call</c>. Every op class — schema tools, data
        /// tools, built-in writes, declarative reads and writes — dispatches inside this
        /// ONE try/catch, so cross-op divergence is impossible by construction: there is
        /// no second catch to drift out of sync (protocol-adapter-security invariants 9
        /// and 10). Before it, only the data and declarative branches carried a catch, so
        /// an identical condition (a failed endpoint/model resolution, a policy denial)
        /// surfaced as a sanitized <c>isError</c> result on <c>bifrost_query</c> but as an
        /// unhandled JSON-RPC fault on <c>bifrost_schema_overview</c> — a differential
        /// wire signal for one condition.
        /// </summary>
        private static async ValueTask<CallToolResult> CallToolAsync(
            IQueryIntentExecutor executor, IMutationIntentExecutor? mutationExecutor, bool writesActive,
            McpToolAccessGate gate, string? endpoint, Func<CancellationToken, ValueTask<IDictionary<string, object?>>> userContextProvider,
            DeclarativeToolDocument? declarativeTools,
            Func<CancellationToken, ValueTask>? beforeRequestAsync, ILogger? logger,
            CallToolRequestParams? parameters, CancellationToken cancellationToken)
        {
            try
            {
                return await DispatchToolAsync(
                    executor, mutationExecutor, writesActive, gate, endpoint, OncePerCall(userContextProvider),
                    declarativeTools, beforeRequestAsync, parameters, cancellationToken);
            }
            catch (Exception e) when (IsMappedCondition(e))
            {
                return ErrorResult(MapConditionMessage(e, logger));
            }
        }

        /// <summary>
        /// The conditions the funnel owns. Kept as ONE predicate shared by the tool funnel
        /// and the resource funnel so the two never drift into catching different sets for
        /// the same seam (invariant 9's catch-set symmetry). <see cref="McpProtocolException"/>
        /// is deliberately excluded: it is the adapter's own protocol-level fault type and
        /// is already the intended wire shape.
        /// </summary>
        /// <summary>
        /// The funnel for the op classes whose wire shape has no <c>isError</c> field
        /// (<c>tools/list</c>, <c>resources/list</c>, <c>resources/read</c>). It catches the
        /// IDENTICAL condition set as the <c>tools/call</c> funnel — the catch-set symmetry
        /// invariant 9 demands — and maps it onto the only shape those responses have, a
        /// protocol error with the same sanitized message. Without it, a condition that is
        /// a clean <c>isError</c> on <c>tools/call</c> escaped these handlers unhandled.
        /// </summary>
        private static async ValueTask<T> MapProtocolConditionsAsync<T>(Func<ValueTask<T>> operation, ILogger? logger)
        {
            try
            {
                return await operation();
            }
            catch (Exception e) when (IsMappedCondition(e))
            {
                throw new McpProtocolException(MapConditionMessage(e, logger), McpErrorCode.InvalidRequest);
            }
        }

        private static bool IsMappedCondition(Exception e) =>
            IsIdentityRefusal(e) || e is ToolPromptException or BifrostExecutionError
                or McpIdentityException;

        /// <summary>
        /// The shared factory's refusals of the presented token itself: an issuer with no mapper, or
        /// two different values for a claim that holds one. Their messages are for the log only.
        /// </summary>
        private static bool IsIdentityRefusal(Exception e) =>
            e is UnmappedOidcIssuerException or AmbiguousClaimException;

        /// <summary>The stable wire code for an authorization/identity refusal. Callers are
        /// agents: they parse this, so it is part of the adapter's public surface.</summary>
        internal const string AccessDeniedCode = "access_denied";

        /// <summary>The stable wire code for a read a schema reload overtook: nothing ran, and the
        /// identical call succeeds when sent again. Agents parse it like the others.</summary>
        internal const string SchemaReloadedCode = "schema_reloaded";

        /// <summary>The stable wire code for any other execution failure.</summary>
        internal const string ExecutionErrorCode = "execution_error";

        /// <summary>
        /// The stable wire code for a value the request carried that cannot be used (one the
        /// database could not read as its column's type, a blank or over-long <c>operation_id</c>):
        /// the agent's to fix, so it is not reported as an execution failure.
        /// </summary>
        internal const string InvalidValueCode = "invalid_value";

        private const string UnresolvedIdentityMessage =
            "Authentication failed: the presented token could not be resolved to an identity.";

        private const string AccessDeniedMessage =
            AccessDeniedCode + ": the server refused this request on authorization grounds — a policy " +
            "denial, or a missing identity/tenant context. Try a table you are permitted to read, or ask " +
            "the user to supply the missing context. The specific reason is recorded server-side only.";

        private const string SchemaReloadedMessage =
            SchemaReloadedCode + ": " + QueryIntentExecutor.StaleModelMessage;

        private const string InvalidValueMessage =
            InvalidValueCode + ": a value in the request is not valid (a value the column cannot hold, or a blank " +
            "or over-long operation_id). Correct the arguments and call again.";

        private const string ExecutionErrorMessage =
            ExecutionErrorCode + ": the request could not be completed. Retrying the identical call is " +
            "unlikely to help. The specific reason is recorded server-side only.";

        /// <summary>
        /// Maps a funnelled condition to its client-facing message.
        ///
        /// <para>Two of the five conditions are types this adapter OWNS and authors, so they are
        /// forwarded verbatim — invariant 3 permits exactly that. <see cref="ToolPromptException"/>
        /// carries a prompt the calling agent acts on (did-you-mean names, allowed-value lists),
        /// always built from the caller's OWN arguments or from the policy-projected visible
        /// schema, never from raw model or driver text. <see cref="McpIdentityException"/>'s
        /// message is a constant that names no issuer, token, session or user.</para>
        ///
        /// <para>The other three are SANITIZED. <see cref="UnmappedOidcIssuerException"/>'s own
        /// message names the issuer, <see cref="AmbiguousClaimException"/>'s the claim.
        /// <see cref="BifrostExecutionError"/> is Bifrost-internal and carries no
        /// type-level signal separating a curated instance from one embedding schema or
        /// infrastructure detail: <c>TenantFilterTransformer</c> tags its fail-closed denial
        /// with <see cref="BifrostExecutionError.AccessDeniedCode"/> while naming the qualified
        /// table and the tenant context-key, and <c>FromDatabaseException</c> can wrap raw driver
        /// text. It is mapped by CONDITION — never by op class (invariant 10) — so a denial keeps
        /// the actionable <see cref="AccessDeniedCode"/> signal an agent needs to recover without
        /// learning a single identifier it was denied.</para>
        /// </summary>
        private static string MapConditionMessage(Exception e, ILogger? logger)
        {
            switch (e)
            {
                case UnmappedOidcIssuerException or AmbiguousClaimException:
                    // Routine for a misconfigured client, so Debug — the issuer or claim belongs here, not on the wire.
                    logger?.LogDebug(e, "MCP request rejected: the presented token could not be resolved to an identity.");
                    return UnresolvedIdentityMessage;
                case BifrostExecutionError denial when denial.ErrorCode == BifrostExecutionError.AccessDeniedCode:
                    // Expected under normal operation (an unscoped or cross-tenant caller), so Debug —
                    // routine denials must not fill an error log.
                    logger?.LogDebug(denial, "MCP request denied by an authorization transformer.");
                    return AccessDeniedMessage;
                case BifrostExecutionError readOnly when readOnly.ErrorCode == ReadOnlyCaller.Code:
                    logger?.LogDebug(readOnly, "MCP write refused: the caller may only read.");
                    return AccessDeniedCode + ": " + ReadOnlyCaller.Message;
                case BifrostExecutionError refused when OperationIdWireRefusal.TextOf(refused) is { } refusalText:
                    // The client's to fix (send an id, use a new one), never a fault to retry, so
                    // Debug like a denial. The text is the per-code constant, never the message.
                    logger?.LogDebug(refused, "MCP write refused for its operation id.");
                    return refusalText;
                case BifrostExecutionError invalid when invalid.ErrorCode is BifrostExecutionError.InvalidValueCode
                    or BifrostQL.Core.Storage.FileStorageErrors.FileReferenceNotAllowedCode:
                    // The caller's to fix, never a fault, so Debug. Fixed text: an authored
                    // INVALID_VALUE message can echo the value (invariant 3).
                    logger?.LogDebug(invalid, "MCP request carried a value that cannot be used.");
                    return InvalidValueMessage;
                case BifrostExecutionError stale when stale.ErrorCode == QueryIntentExecutor.StaleModelCode:
                    // A schema reload overtook the read. Untagged, it fell to execution_error,
                    // whose text tells the agent a retry is "unlikely to help" (the opposite of
                    // true) and was logged at Error. The text is the core's fixed one.
                    logger?.LogDebug(stale, "MCP read overtaken by a schema reload.");
                    return SchemaReloadedMessage;
                case BifrostExecutionError fault:
                    logger?.LogError(fault, "MCP request failed during execution.");
                    return ExecutionErrorMessage;
                default:
                    return e.Message;
            }
        }

        private static async ValueTask<CallToolResult> DispatchToolAsync(
            IQueryIntentExecutor executor, IMutationIntentExecutor? mutationExecutor, bool writesActive,
            McpToolAccessGate gate, string? endpoint, Func<CancellationToken, ValueTask<IDictionary<string, object?>>> userContextProvider,
            DeclarativeToolDocument? declarativeTools,
            Func<CancellationToken, ValueTask>? beforeRequestAsync,
            CallToolRequestParams? parameters, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (parameters is null)
                throw new McpProtocolException("Missing tool call parameters.", McpErrorCode.InvalidParams);

            // ENABLE GATE FIRST for the built-in write tools — before role gating, argument
            // parsing, model lookup, or intent construction. A disabled write surface builds
            // zero intent and cannot be probed for behavior (protocol-adapter-security
            // invariant 7b). Symmetric with the declarative write branch below, which gates
            // the same way and returns the same constant message: falling through to the
            // generic "Unknown tool" fault made the disabled surface probeable, because
            // reaching it first ran a live model load.
            if (!writesActive && WriteTools.IsWriteTool(parameters.Name))
                return DisabledWriteSurfaceResult(parameters.Name);

            // Re-establish identity for THIS request before anything reads it. Placed after
            // the write gate (a static deployment posture, which must stay the first check)
            // and before the role gate, which needs the caller's roles.
            if (beforeRequestAsync is not null)
                await beforeRequestAsync(cancellationToken);

            // Fail-closed tool gating: refuse a role-gated tool the caller may not see BEFORE building any
            // intent, so a hidden tool cannot be invoked by name even though it was excluded from the list.
            // Roles come only from the shared factory's user context (ResolveRoles); an unresolved identity
            // has no roles and is refused.
            if (gate.GatesAnything && gate.IsGated(parameters.Name)
                && !gate.IsVisible(parameters.Name, await ResolveRolesAsync(userContextProvider, cancellationToken)))
            {
                return ErrorResult($"Tool '{parameters.Name}' is not available for the current identity.");
            }

            var declarative = declarativeTools?.Tools.FirstOrDefault(tool => tool.Name == parameters.Name);
            if (declarative is { IsMutation: true } && !writesActive)
                return DisabledWriteSurfaceResult(parameters.Name);

            // Every tool refuses an argument its input schema does not declare, before anything
            // runs: dropped silently, it reads as applied.
            if (InputSchemaOf(parameters.Name, declarative, writesActive) is { } inputSchema
                && ToolArguments.UnknownArgumentMessage(parameters.Name, inputSchema, parameters.Arguments) is { } unknown)
            {
                // Identity first: a caller who establishes none is told that, not the tool's arguments.
                await userContextProvider(cancellationToken);
                return ErrorResult(unknown);
            }

            // Data tools (read + write): argument mistakes surface as prompt-style tool
            // errors (ToolPromptException), and execution-layer rejections (missing tenant
            // context, policy-denied column, unsupported filter shape) surface the same
            // way — both are actionable by the calling agent, so neither becomes a
            // protocol fault. The mapping lives in the caller's single funnel.
            var isReadTool = parameters.Name is DataTools.QueryToolName or DataTools.RowContextToolName
                or AggregateTools.ToolName or SearchTools.ToolName;
            if (isReadTool || (writesActive && WriteTools.IsWriteTool(parameters.Name)))
            {
                var payload = parameters.Name switch
                {
                    DataTools.QueryToolName => await DataTools.ExecuteQueryAsync(executor, endpoint, userContextProvider, parameters, cancellationToken),
                    DataTools.RowContextToolName => await DataTools.ExecuteRowContextAsync(executor, endpoint, userContextProvider, parameters, cancellationToken),
                    AggregateTools.ToolName => await AggregateTools.ExecuteAsync(executor, endpoint, userContextProvider, parameters, cancellationToken),
                    SearchTools.ToolName => await SearchTools.ExecuteAsync(executor, endpoint, userContextProvider, parameters, cancellationToken),
                    _ => await WriteTools.ExecuteAsync(executor, mutationExecutor!, endpoint, userContextProvider, parameters, cancellationToken),
                };
                return StructuredResult(payload);
            }

            // Declarative tools: same unskippable intent path (transformers apply) and the
            // same funnel as every other op class. The gate check above already refused any
            // role-gated declarative tool the caller may not see.
            // One model for the check and the run: a reload between them could not slip a model
            // the check never saw under the call.
            var declarativeModel = declarative is null
                ? null
                : await executor.GetModelAsync(endpoint, await userContextProvider(cancellationToken));
            if (declarative is not null && !DeclarativeToolAvailability.IsAvailable(declarative, declarativeModel!))
                return ErrorResult(DeclarativeToolAvailability.UnavailableMessage(declarative.Name));
            if (declarative is { IsMutation: true })
            {
                // The enable gate already ran above, so writesActive holds here and implies a
                // non-null mutationExecutor by construction.
                IReadOnlyDictionary<string, JsonElement> mutationArgs = parameters.Arguments is null
                    ? new Dictionary<string, JsonElement>()
                    : new Dictionary<string, JsonElement>(parameters.Arguments);
                return StructuredResult(await DeclarativeMutationTool.ExecuteAsync(
                    mutationExecutor!, executor, declarative, endpoint, mutationArgs, await userContextProvider(cancellationToken), cancellationToken));
            }
            if (declarative is not null)
            {
                IReadOnlyDictionary<string, JsonElement> arguments = parameters.Arguments is null
                    ? new Dictionary<string, JsonElement>()
                    : new Dictionary<string, JsonElement>(parameters.Arguments);
                return StructuredResult(await DeclarativeToolSurface.ExecuteAsync(
                    declarative, declarativeModel!, executor, endpoint,
                    arguments, await userContextProvider(cancellationToken), cancellationToken));
            }

            var callerContext = await userContextProvider(cancellationToken);
            var model = await executor.GetModelAsync(endpoint, callerContext);
            // Introspection is filtered by the SAME evaluator the data path calls, under
            // the SAME identity projection, fail-closed (protocol-adapter-security
            // invariant 4). The schema tools previously read the raw model, so an
            // unauthenticated caller in the default FailClosed mode enumerated every
            // table, key, FK edge and column it could not read a single row of.
            var visible = SchemaReadVisibility.Project(model, callerContext);
            switch (parameters.Name)
            {
                case SchemaOverviewToolName:
                {
                    var detail = GetStringArgument(parameters, "detail") ?? "summary";
                    if (detail is not ("summary" or "full"))
                        return ErrorResult($"Invalid detail '{detail}'. Allowed values: summary, full.");
                    return StructuredResult(SchemaDescriber.BuildOverview(visible, fullDetail: detail == "full"));
                }
                case DescribeTableToolName:
                {
                    var tableName = GetStringArgument(parameters, "table");
                    if (string.IsNullOrWhiteSpace(tableName))
                        return ErrorResult("Missing required argument 'table'. Call bifrost_schema_overview to list the available tables.");
                    // A policy-denied table takes the SAME path as a table that does not
                    // exist — same message, same table list — so describe_table is not an
                    // existence oracle for tables the caller may not read.
                    var table = SchemaReadVisibility.FindByClientName(visible, tableName);
                    if (table is null)
                        return ErrorResult(SchemaDescriber.UnknownTableMessage(visible, tableName));
                    return StructuredResult(SchemaDescriber.BuildTableDescription(table, visible));
                }
                default:
                    throw new McpProtocolException($"Unknown tool '{parameters.Name}'.", McpErrorCode.InvalidParams);
            }
        }

        private static JsonElement? InputSchemaOf(string toolName, DeclarativeToolDefinition? declarative, bool writesActive)
        {
            if (declarative is null)
                return BuildTools(writesActive).FirstOrDefault(tool => tool.Name == toolName)?.InputSchema;
            return declarative.IsMutation
                ? DeclarativeMutationTool.BuildTool(declarative).InputSchema
                : DeclarativeToolSurface.InputSchema(declarative);
        }

        private static async ValueTask<ListResourcesResult> ListResourcesAsync(
            IQueryIntentExecutor executor, string? endpoint,
            Func<CancellationToken, ValueTask<IDictionary<string, object?>>> userContextProvider, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var callerContext = await userContextProvider(cancellationToken);
            var model = await executor.GetModelAsync(endpoint, callerContext);
            // Same gate as the schema tools: a resource per table the caller may READ,
            // never one per table in the model (invariant 4).
            var visible = SchemaReadVisibility.Project(model, callerContext);
            var resources = new List<Resource>
            {
                new()
                {
                    Uri = OverviewResourceUri,
                    Name = "schema-overview",
                    Title = "Database schema overview",
                    Description = "Full-detail schema map: every table with columns, keys, relationships, and behavior notes.",
                    MimeType = JsonMimeType,
                },
            };
            // A bare name two visible tables share is listed schema-qualified, so every URI
            // listed here resolves back through ReadResourceAsync's FindByClientName.
            resources.AddRange(visible
                .Select(v => SchemaReadVisibility.ClientName(visible, v.Table))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .Select(name => new Resource
                {
                    Uri = TableResourceUriPrefix + Uri.EscapeDataString(name),
                    Name = name,
                    Title = $"Table {name}",
                    Description = $"Columns, keys, foreign keys, and behavior notes for table '{name}'.",
                    MimeType = JsonMimeType,
                }));
            return new ListResourcesResult { Resources = resources };
        }

        private static async ValueTask<ReadResourceResult> ReadResourceAsync(
            IQueryIntentExecutor executor, string? endpoint,
            Func<CancellationToken, ValueTask<IDictionary<string, object?>>> userContextProvider,
            ReadResourceRequestParams? parameters, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = parameters?.Uri;
            if (string.IsNullOrEmpty(uri) || !uri.StartsWith(TableResourceUriPrefix, StringComparison.Ordinal))
                throw new McpProtocolException(
                    $"Unknown resource '{uri}'. Schema resources live under {TableResourceUriPrefix}: {OverviewResourceUri} or {TableResourceUriPrefix}{{table}}.",
                    McpErrorCode.ResourceNotFound);

            var callerContext = await userContextProvider(cancellationToken);
            var model = await executor.GetModelAsync(endpoint, callerContext);
            var visible = SchemaReadVisibility.Project(model, callerContext);
            if (string.Equals(uri, OverviewResourceUri, StringComparison.Ordinal))
                return JsonResource(uri, SchemaDescriber.BuildOverview(visible, fullDetail: true));

            var tableName = Uri.UnescapeDataString(uri.Substring(TableResourceUriPrefix.Length));
            // Policy-denied and non-existent resolve identically — same error, same code,
            // same table list — so the resource URI space is not an existence oracle.
            var table = SchemaReadVisibility.FindByClientName(visible, tableName);
            if (table is null)
                throw new McpProtocolException(SchemaDescriber.UnknownTableMessage(visible, tableName), McpErrorCode.ResourceNotFound);
            return JsonResource(uri, SchemaDescriber.BuildTableDescription(table, visible));
        }

        private static string? GetStringArgument(CallToolRequestParams parameters, string name)
        {
            if (parameters.Arguments is null || !parameters.Arguments.TryGetValue(name, out var value))
                return null;
            return value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : value.GetRawText();
        }

        private static CallToolResult StructuredResult(JsonObject payload) => new()
        {
            StructuredContent = JsonSerializer.SerializeToElement(payload, McpJsonUtilities.DefaultOptions),
            Content = [new TextContentBlock { Text = payload.ToJsonString() }],
        };

        /// <summary>
        /// The single refusal every disabled write tool returns — built-in and declarative
        /// alike, so the two op classes give the identical wire signal for the identical
        /// condition (invariant 9). It is a constant: it depends on nothing but the tool
        /// name, so it carries no probe channel.
        /// </summary>
        private static CallToolResult DisabledWriteSurfaceResult(string toolName) => ErrorResult(
            $"Tool '{toolName}' is a write tool and the MCP write surface is disabled. " +
            "Enable writes on the server to use it.");

        private static CallToolResult ErrorResult(string message) => new()
        {
            IsError = true,
            Content = [new TextContentBlock { Text = message }],
        };

        private static ReadResourceResult JsonResource(string uri, JsonObject payload) => new()
        {
            Contents =
            [
                new TextResourceContents
                {
                    Uri = uri,
                    MimeType = JsonMimeType,
                    Text = payload.ToJsonString(),
                },
            ],
        };

        private static JsonElement ParseSchema(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
    }
}
