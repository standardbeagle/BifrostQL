using System.IO.Pipelines;
using System.Text.Json;
using BifrostQL.AdapterConformance;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace BifrostQL.Mcp.Test
{
    /// <summary>
    /// Runs the shared protocol-adapter security-conformance suite against the MCP front door.
    /// Every read and write is issued as REAL MCP tool traffic — a JSON-RPC tools/call over an
    /// in-memory stream transport, through the official SDK client/server pair — so the facts prove
    /// the TOOL LAYER (bifrost_query / bifrost_insert / bifrost_update / bifrost_delete), not a
    /// shortcut into <see cref="IQueryIntentExecutor"/> / <see cref="IMutationIntentExecutor"/>. The
    /// MCP server is bound to the base fixture's real transformer-pipeline executors and SQL-capture
    /// observer (nothing is registered on the HTTP endpoint options, like the RESP derivation), so
    /// tenant isolation, soft-delete, policy read guards, parameterization and the mutation
    /// transformer chain are all proven on the wire.
    ///
    /// <para><b>Writes.</b> <see cref="AdapterSupportsMutations"/> is true — the write tools MUST
    /// prove tenant pinning, cross-tenant no-op, soft-delete and fail-closed identity — and the MCP
    /// wire has a genuine row-creating verb (bifrost_insert), so <see cref="AdapterSupportsInserts"/>
    /// stays true. Rejections surface as the tool's own error text, sanitized to the adapter's
    /// stable <c>access_denied</c> code — see <see cref="ExpectedRejectionFragment"/>.</para>
    /// </summary>
    public sealed class McpProtocolAdapterConformanceTests : ProtocolAdapterConformanceTests
    {
        // MCP is driven on its own in-memory front door bound to the base fixture's real executors,
        // so nothing is registered on the HTTP endpoint options.
        protected override void RegisterAdapter(BifrostMultiDbOptions options) { }

        protected override bool AdapterSupportsMutations => true;

        // A write to an operation-id: required table that sends no operation_id is refused, and the
        // refusal must reach the client as OPERATION_ID_REQUIRED, not as an internal error.
        protected override bool AdapterSupportsOperationIdRefusal => true;

        // The write tools carry an operation id as their operation_id argument (#89). Every MCP
        // write records it, so there is no unrecordable write to refuse as unsupported.
        protected override bool AdapterCarriesOperationId => true;
        protected override bool AdapterSupportsUnrecordableWrite => false;
        protected override string InvalidValueWireFragment => "invalid_value";

        /// <summary>
        /// MCP sanitizes every <see cref="BifrostExecutionError"/> before it reaches the wire
        /// (invariant 3): the canonical server fragments name a schema-qualified table, a tenant
        /// context-key or a policy-denied column, none of which an agent needs in order to
        /// recover. It answers with the stable <c>access_denied</c> code instead. The ASSERT is
        /// unchanged — the read/write is still rejected and nothing is delivered or written; only
        /// the EXPECTED text is adapter-relative.
        ///
        /// <para>ONE override covers the fail-closed identity facts, and that is the point:
        /// the funnel maps by CONDITION, never by op class, so an authorization refusal carries
        /// the identical code on every path (invariant 10's parity requirement). A separate
        /// override per fact would be the first sign that parity had been lost.</para>
        /// </summary>
        protected override string ExpectedRejectionFragment(string canonicalServerFragment) =>
            "access_denied";

        // Reject, not omit: bifrost_query's field validation resolves the caller's field list
        // against the caller-scoped visibility projection, so the denied column answers EXACTLY as
        // a nonexistent one ("Unknown column", listing only the columns this caller may read —
        // invariant 4). The fixture's documents table is readable (policy-actions: read), so the
        // refusal is the column guard's, not a table-level denial.
        protected override DeniedColumnSelectionExpectation DeniedColumnSelection => DeniedColumnSelectionExpectation.Reject;

        // Selecting the denied column: the same unknown-column refusal as a nonexistent field.
        protected override string ExpectedSelectRejectionFragment(string canonicalServerFragment) => "Unknown column";

        // Filtering on the denied column: same unknown-column refusal — a predicate naming a
        // column the caller cannot see is refused, never silently dropped (a dropped predicate
        // would return rows the caller's filter excluded).
        protected override string ExpectedFilterRejectionFragment(string canonicalServerFragment) => "Unknown column";

        protected override async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ExecuteReadAsync(
            ConformanceReadRequest request)
        {
            var args = new Dictionary<string, object?>
            {
                ["table"] = request.Table,
                ["fields"] = request.Columns,
            };
            if (request.Filter is not null)
                args["filter"] = request.Filter;

            var payload = await CallToolAsync(request.Principal, enableWrites: false, "bifrost_query", args);
            return payload.GetProperty("rows").EnumerateArray()
                .Select(row => (IReadOnlyDictionary<string, object?>)row.EnumerateObject()
                    .ToDictionary(p => p.Name, p => DecodeJson(p.Value), StringComparer.Ordinal))
                .ToList();
        }

        protected override async Task<object?> ExecuteMutationAsync(ConformanceMutationRequest request)
        {
            var (tool, args) = request.Action switch
            {
                ConformanceMutationAction.Insert => ("bifrost_insert", new Dictionary<string, object?>
                {
                    ["table"] = request.Table,
                    ["values"] = request.Data,
                }),
                ConformanceMutationAction.Update => ("bifrost_update", new Dictionary<string, object?>
                {
                    ["table"] = request.Table,
                    ["id"] = request.PrimaryKey,
                    ["set"] = request.Data,
                }),
                ConformanceMutationAction.Delete => ("bifrost_delete", new Dictionary<string, object?>
                {
                    ["table"] = request.Table,
                    ["id"] = request.PrimaryKey,
                }),
                _ => throw new ArgumentOutOfRangeException(nameof(request), request.Action, "unknown mutation action"),
            };
            if (request.OperationId is not null)
                args["operation_id"] = request.OperationId;

            var payload = await CallToolAsync(request.Principal, enableWrites: true, tool, args);
            return DecodeJson(payload.GetProperty("result"));
        }

        // ---- (c2) table existence probe -------------------------------------
        //
        // Every read tool that takes a table name, plus the per-table schema resource. Each answer is
        // the tool result's raw JSON (isError, content text, structured payload) or the JSON-RPC error.

        protected override bool AdapterSupportsTableExistenceProbe => true;

        protected override async Task<string> ProbeTableWriteAsync(string table, System.Security.Claims.ClaimsPrincipal principal)
        {
            var transcript = new System.Text.StringBuilder();
            await WithClientAsync(principal, enableWrites: true, client => AppendCallsAsync(client, transcript, new (string, Dictionary<string, object?>)[]
            {
                ("bifrost_insert", new() { ["table"] = table, ["values"] = new Dictionary<string, object?> { ["nosuch"] = 1 } }),
                ("bifrost_insert", new() { ["table"] = table }),
                ("bifrost_update", new() { ["table"] = table, ["id"] = 999, ["set"] = new Dictionary<string, object?> { ["secret"] = "x" } }),
                ("bifrost_update", new() { ["table"] = table, ["id"] = new[] { 1, 2 }, ["set"] = new Dictionary<string, object?> { ["nosuch"] = 1 } }),
                ("bifrost_delete", new() { ["table"] = table, ["id"] = 999 }),
                ("bifrost_delete", new() { ["table"] = "main." + table, ["id"] = 999 }),
                ("bifrost_delete", new() { ["table"] = table }),
            }));
            return transcript.ToString();
        }

        private static async Task AppendCallsAsync(
            McpClient client, System.Text.StringBuilder transcript, IEnumerable<(string Tool, Dictionary<string, object?> Args)> calls)
        {
            foreach (var (tool, args) in calls)
            {
                transcript.Append(tool).Append(" => ");
                try
                {
                    transcript.Append(JsonSerializer.Serialize(await client.CallToolAsync(tool, args)));
                }
                catch (McpException ex)
                {
                    transcript.Append("rpc-error ").Append(ex.Message);
                }
                transcript.Append('\n');
            }
        }

        protected override async Task<string> ProbeTableReadAsync(string table, System.Security.Claims.ClaimsPrincipal principal)
        {
            var calls = new (string Tool, Dictionary<string, object?> Args)[]
            {
                ("bifrost_describe_table", new() { ["table"] = table }),
                ("bifrost_query", new() { ["table"] = table, ["fields"] = new[] { "id" } }),
                ("bifrost_query", new() { ["table"] = table }),
                ("bifrost_aggregate", new() { ["table"] = table, ["measures"] = new[] { new Dictionary<string, object?> { ["fn"] = "count" } } }),
                ("bifrost_row_context", new() { ["table"] = table, ["id"] = 1 }),
            };
            var transcript = new System.Text.StringBuilder();
            await WithClientAsync(principal, enableWrites: false, async client =>
            {
                await AppendCallsAsync(client, transcript, calls);
                transcript.Append("resource => ");
                try
                {
                    transcript.Append(JsonSerializer.Serialize(await client.ReadResourceAsync("bifrost://schema/" + table)));
                }
                catch (McpException ex)
                {
                    transcript.Append("rpc-error ").Append(ex.Message);
                }
                transcript.Append('\n');
            });
            return transcript.ToString();
        }

        /// <summary>
        /// Spins up a fresh in-memory MCP server bound to the base fixture's real executors with the
        /// caller's identity, issues one tools/call over the wire, and returns the structured payload.
        /// A tool error is re-thrown carrying the server's message so the kit's fail-closed facts see
        /// a real rejection (never swallowed) — exactly the contract the base class requires.
        /// </summary>
        private async Task<JsonElement> CallToolAsync(
            System.Security.Claims.ClaimsPrincipal? principal, bool enableWrites, string tool, Dictionary<string, object?> args)
        {
            JsonElement payload = default;
            await WithClientAsync(principal, enableWrites, async client =>
            {
                var result = await client.CallToolAsync(tool, args);
                if (result.IsError == true)
                    throw new InvalidOperationException(result.Content.OfType<TextContentBlock>().Single().Text);
                payload = result.StructuredContent!.Value;
            });
            return payload;
        }

        private async Task WithClientAsync(
            System.Security.Claims.ClaimsPrincipal? principal, bool enableWrites, Func<McpClient, Task> body)
        {
            var executor = Host.Services.GetRequiredService<IQueryIntentExecutor>();
            var mutation = Host.Services.GetRequiredService<IMutationIntentExecutor>();
            var factory = Host.Services.GetRequiredService<IBifrostAuthContextFactory>();

            // The stdio adapter's production projection, run per tool call: a null principal is the
            // AnonymousDev opt-in (an empty context, fail-closed on tenant tables) and a tenant
            // principal projects its scope — the same shared factory seam every transport uses.
            var provider = McpTestIdentities.ProviderFor(factory, Host.Services, principal);
            var options = BifrostMcpServerFactory.CreateServerOptions(
                executor, EndpointPath, userContextProviderAsync: provider,
                mutationExecutor: mutation, enableWrites: enableWrites);

            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            var transport = new StreamServerTransport(
                clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), serverName: "BifrostQL-conformance");
            await using var server = McpServer.Create(transport, options, loggerFactory: null, serviceProvider: null);
            using var stop = new CancellationTokenSource();
            var run = server.RunAsync(stop.Token);
            var client = await McpClient.CreateAsync(new StreamClientTransport(
                serverInput: clientToServer.Writer.AsStream(), serverOutput: serverToClient.Reader.AsStream()));
            try
            {
                await body(client);
            }
            finally
            {
                await client.DisposeAsync();
                await stop.CancelAsync();
                try { await run; } catch (OperationCanceledException) { }
            }
        }

        private static object? DecodeJson(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.GetDouble(),
            JsonValueKind.True or JsonValueKind.False => element.GetBoolean(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => element.GetRawText(),
        };
    }
}
