using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.AdapterConformance;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// Runs the shared protocol-adapter security-conformance suite against the BINARY WEBSOCKET
    /// transport (<c>/bifrost-ws</c>, <see cref="BifrostBinaryMiddleware"/>) — the front door the
    /// BifrostQL UI's transport toggle routes every editor query through.
    ///
    /// <para>It is a full kit citizen, not an exception: the transport carries arbitrary GraphQL
    /// text, so every conformance request translates onto its real wire (a real WebSocket upgrade
    /// against the TestServer, real protobuf frames), and both the read and the mutation facts
    /// apply unchanged. The one thing it does not share with the other derivations is HOSTING — it
    /// is HTTP middleware rather than a Kestrel <c>ConnectionHandler</c>-hosted
    /// <c>IProtocolAdapter</c> — which is what <see cref="ConfigureAdapterPipeline"/> exists for.</para>
    ///
    /// <para>The claims header below stands in for the deployment's authentication middleware
    /// (the same role <c>RoleHeaderAuthHandler</c> plays for the app-metadata suite): it puts a
    /// <see cref="ClaimsPrincipal"/> on the upgrade request's <see cref="HttpContext"/> and stops
    /// there. Everything the facts prove happens AFTER that — the middleware projecting that
    /// principal through <see cref="IBifrostAuthContextFactory"/> and executing through the shared
    /// engine, where the transformer chain is unskippable.</para>
    /// </summary>
    public sealed class BinaryTransportConformanceTests : ProtocolAdapterConformanceTests
    {
        private const string SocketPath = "/bifrost-ws";
        private const string ClaimsHeader = "X-Test-Claims";

        // Reject: the binary wire carries arbitrary GraphQL text, so the selection is an explicit
        // field list the engine's column guard refuses — the same shape the HTTP GraphQL front door produces.
        protected override DeniedColumnSelectionExpectation DeniedColumnSelection => DeniedColumnSelectionExpectation.Reject;

        private uint _requestId;

        // The binary transport is not an IProtocolAdapter — it is mounted as middleware below.
        protected override void RegisterAdapter(BifrostMultiDbOptions options) { }

        protected override void ConfigureAdapterServices(IServiceCollection services)
            => services.AddBifrostEngine();

        protected override void ConfigureAdapterPipeline(IApplicationBuilder app)
        {
            // Stands in for the deployment's authentication middleware: lands a principal on the
            // upgrade request and nothing more.
            app.Use(async (context, next) =>
            {
                var header = context.Request.Headers[ClaimsHeader].ToString();
                if (!string.IsNullOrEmpty(header))
                    context.User = DecodePrincipal(header);
                await next(context);
            });
            // The HTTP GraphQL front door on the same host, so a parity fact can send one query
            // down both wires under one identity and compare the codes.
            app.UseBifrostEndpoints();
            app.UseWebSockets();
            app.UseBifrostBinary(SocketPath, graphqlPath: EndpointPath);
        }

        // Query and mutation both travel the same wire and the same engine call; the transport
        // exposes writes, so it must prove the mutation facts too.
        protected override bool AdapterSupportsMutations => true;

        // The binary wire is an alternate wire for the GraphQL surface, so the refusal must reach
        // its client named, as GraphQL names it in extensions.code.
        protected override bool AdapterSupportsOperationIdRefusal => true;

        protected override async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ExecuteReadAsync(
            ConformanceReadRequest request)
        {
            var table = await TableAsync(request.Table);
            var columns = string.Join(" ", request.Columns.Select(c => GraphQlColumn(table, c)));
            var filter = request.Filter is null ? "" : $"(filter: {RenderFilter(table, request.Filter)})";
            var query = $"{{ {table.GraphQlName}{filter} {{ data {{ {columns} }} }} }}";

            var payload = await SendAsync(BifrostMessageType.Query, query, request.Principal);
            return DecodeRows(payload, table);
        }

        // The wire carries GraphQL text, so it carries the _operationId argument too.
        protected override bool AdapterCarriesOperationId => true;

        protected override Task<object?> ExecuteMutationAsync(ConformanceMutationRequest request)
            => SendMutationAsync(request, request.Action switch
            {
                ConformanceMutationAction.Insert => "insert",
                ConformanceMutationAction.Update => "update",
                ConformanceMutationAction.Delete => "delete",
                _ => throw new ArgumentOutOfRangeException(nameof(request), request.Action, "Unknown action."),
            });

        // sync: is a write the server cannot record an operation id for.
        protected override Task<object?> ExecuteUnrecordableMutationAsync(ConformanceMutationRequest request)
            => SendMutationAsync(request, "sync");

        private async Task<object?> SendMutationAsync(ConformanceMutationRequest request, string verb)
        {
            var table = await TableAsync(request.Table);

            var fields = new List<string>();
            // Update/delete address the row by its primary key positionally (composite-key safe);
            // insert carries only the supplied column values.
            if (request.PrimaryKey is { Count: > 0 })
            {
                var keys = table.KeyColumns.ToList();
                if (keys.Count != request.PrimaryKey.Count)
                    throw new InvalidOperationException(
                        $"Table '{table.DbName}' has {keys.Count} key column(s); the request supplied {request.PrimaryKey.Count}.");
                for (var i = 0; i < keys.Count; i++)
                    fields.Add($"{keys[i].GraphQlName}: {RenderValue(request.PrimaryKey[i])}");
            }
            var supplied = new HashSet<string>(request.Data.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in request.Data)
                fields.Add($"{GraphQlColumn(table, entry.Key)}: {RenderValue(entry.Value)}");

            if (verb != "delete")
                foreach (var required in RequiredColumnsMissingFrom(table, supplied))
                    fields.Add($"{required.GraphQlName}: {RenderValue(WireValueFor(table, required, request.Principal))}");

            var operationId = request.OperationId is null ? "" : $", _operationId: {RenderValue(request.OperationId)}";
            var mutation = $"mutation {{ {table.GraphQlName}({verb}: {{ {string.Join(", ", fields)} }}{operationId}) }}";
            var payload = await SendAsync(BifrostMessageType.Mutation, mutation, request.Principal);

            using var document = JsonDocument.Parse(payload);
            return document.RootElement.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty(table.GraphQlName, out var value)
                    ? value.ToString()
                    : null;
        }

        /// <summary>
        /// The generated GraphQL insert/update input types mark every non-nullable column REQUIRED,
        /// so a request the kit expresses with only the columns it cares about would be rejected by
        /// schema validation before any security transformer ran — a vacuous pass dressed as a
        /// fail-closed one. The derivation therefore fills the columns the WIRE demands, exactly as
        /// a real client must, and nothing else.
        /// </summary>
        private static IEnumerable<ColumnDto> RequiredColumnsMissingFrom(IDbTable table, HashSet<string> supplied) =>
            table.Columns.Where(c =>
                !c.IsNullable && !c.IsPrimaryKey && !c.IsIdentity && !c.IsComputed && !supplied.Contains(c.ColumnName));

        /// <summary>
        /// The value a real client would put in a required column the conformance request omitted.
        /// For the table's TENANT column that is the caller's own tenant claim — the honest client
        /// value, and the one that leaves the cross-tenant facts able to fail: a working transformer
        /// scopes the write away, a broken one hijacks the target row. With no caller identity at
        /// all there is no claim to copy, so a placeholder goes on the wire and the write must be
        /// refused for the ABSENCE of identity, not for a malformed frame.
        /// </summary>
        private static object? WireValueFor(IDbTable table, ColumnDto column, ClaimsPrincipal? principal)
        {
            if (IsTenantColumn(table, column))
                return principal?.FindFirst(Auth.LocalAuthClaims.Tenant)?.Value ?? "no-tenant-claim";
            return column.IsNullable ? null : "conformance-required";
        }

        private static bool IsTenantColumn(IDbTable table, ColumnDto column) =>
            table.Metadata.TryGetValue(MetadataKeys.Security.TenantFilter, out var raw)
            && raw is string tenantColumn
            && string.Equals(tenantColumn.Trim(), column.ColumnName, StringComparison.OrdinalIgnoreCase);

        // ---- the wire ------------------------------------------------------

        /// <summary>
        /// Opens a real WebSocket to <c>/bifrost-ws</c>, sends one protobuf request frame and
        /// returns the response payload. A server-side rejection (an Error frame, or a Result
        /// frame carrying GraphQL errors) is thrown, never swallowed — the kit's fail-closed facts
        /// are only meaningful if the suite cannot mistake a rejection for an empty result set.
        /// </summary>
        private async Task<byte[]> SendAsync(BifrostMessageType type, string query, ClaimsPrincipal? principal, string variablesJson = "")
        {
            var response = await ExchangeAsync(type, query, principal, variablesJson);

            // Each error reads "CODE: message" when the frame carries its code (ErrorCodes,
            // index for index with Errors), so the kit's named-refusal facts see the code the
            // client receives, from the field that carries it.
            if (response.Type == BifrostMessageType.Error || response.Errors.Count > 0)
                throw new InvalidOperationException(string.Join(" | ", response.Errors.Select((message, i) =>
                    i < response.ErrorCodes.Count && response.ErrorCodes[i].Length > 0
                        ? response.ErrorCodes[i] + ": " + message
                        : message)));

            return response.Payload;
        }

        /// <summary>One request frame out, the decoded response frame back, nothing thrown.</summary>
        private async Task<BifrostMessage> ExchangeAsync(BifrostMessageType type, string query, ClaimsPrincipal? principal, string variablesJson = "")
        {
            var client = Host.GetTestServer().CreateWebSocketClient();
            client.ConfigureRequest = context =>
            {
                if (principal is not null)
                    context.Headers[ClaimsHeader] = EncodePrincipal(principal);
            };

            var uri = new UriBuilder(Host.GetTestServer().BaseAddress) { Scheme = "ws", Path = SocketPath }.Uri;
            using var socket = await client.ConnectAsync(uri, CancellationToken.None);

            var request = new BifrostMessage
            {
                RequestId = ++_requestId,
                Type = type,
                Query = query,
                VariablesJson = variablesJson,
            };
            var bytes = request.ToBytes();
            await socket.SendAsync(bytes, WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);

            var buffer = new byte[64 * 1024];
            var received = await socket.ReceiveAsync(buffer, CancellationToken.None);
            var response = BifrostMessage.FromBytes(buffer, 0, received.Count);

            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
            return response;
        }

        // ---- GraphQL error-code parity with the HTTP wire ---------------------

        /// <summary>
        /// The same refused request over HTTP GraphQL and over the binary wire, under the same
        /// identity, carries the same code: HTTP in each error's <c>extensions.code</c>, binary in
        /// <see cref="BifrostMessage.ErrorCodes"/> (field 14) index for index with
        /// <see cref="BifrostMessage.Errors"/>, and in the payload's own errors when the frame
        /// carries one. The message text is equal too: the binary wire no longer rewrites an
        /// operation-id refusal into <c>CODE: description</c>. One case per refusal kind: a policy
        /// denial (selecting the policy-read-denied <c>documents.body</c>) and an operation-id
        /// refusal (an update of the <c>operation-id: required</c> ledger with no id).
        /// </summary>
        [Theory]
        [InlineData(BifrostMessageType.Query, "{ documents { data { id body } } }", "ACCESS_DENIED")]
        [InlineData(BifrostMessageType.Mutation, "mutation { ledger(update: { id: 1, name: \"unrecorded\" }) }", "OPERATION_ID_REQUIRED")]
        public async Task RefusedRequest_CarriesTheSameCodeAndMessage_OverHttpAndBinary(
            BifrostMessageType type, string query, string expectedCode)
        {
            var principal = TenantPrincipal("user-a", "tenant-a");

            var http = Host.GetTestServer().CreateClient();
            http.DefaultRequestHeaders.Add(ClaimsHeader, EncodePrincipal(principal));
            var httpResponse = await http.PostAsync(EndpointPath, new StringContent(
                JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json"));
            using var httpBody = JsonDocument.Parse(await httpResponse.Content.ReadAsStringAsync());
            var httpErrors = httpBody.RootElement.GetProperty("errors").EnumerateArray()
                .Select(e => (
                    Message: e.GetProperty("message").GetString(),
                    Code: e.TryGetProperty("extensions", out var ext) && ext.TryGetProperty("code", out var c)
                        ? c.GetString() : "")).ToArray();
            httpErrors.Select(e => e.Code).Should().Contain(expectedCode,
                "the fixture must actually produce the refusal over HTTP, or the parity below is vacuous");

            var frame = await ExchangeAsync(type, query, principal);

            frame.ErrorCodes.Should().Equal(httpErrors.Select(e => e.Code),
                "each binary error carries the code HTTP puts in its extensions.code, index for index");
            frame.Errors.Should().Equal(httpErrors.Select(e => e.Message),
                "the binary error text is the GraphQL message, not a code-prefixed rewrite");
            frame.Errors.Should().NotContain(m => m.StartsWith(expectedCode + ":"),
                "the code travels in its own field, never in the text");

            if (frame.Payload.Length > 0)
            {
                using var payload = JsonDocument.Parse(frame.Payload);
                if (payload.RootElement.TryGetProperty("errors", out var payloadErrors))
                    payloadErrors.EnumerateArray()
                        .Select(e => e.TryGetProperty("extensions", out var ext) && ext.TryGetProperty("code", out var c)
                            ? c.GetString() : "")
                        .Should().Equal(httpErrors.Select(e => e.Code),
                            "the payload's own errors carry the same extensions.code as the HTTP body");
            }
        }

        /// <summary>
        /// Control for the parity fact: a request that succeeds writes no
        /// <see cref="BifrostMessage.ErrorCodes"/> entry, so the field's presence means an error.
        /// </summary>
        [Fact]
        public async Task SuccessfulRequest_CarriesNoErrorCodes()
        {
            var frame = await ExchangeAsync(BifrostMessageType.Query, "{ documents { data { id title } } }",
                TenantPrincipal("user-a", "tenant-a"));
            frame.Errors.Should().BeEmpty();
            frame.ErrorCodes.Should().BeEmpty();
        }

        // ---- GraphQL encoding / decoding ------------------------------------

        private async Task<IDbTable> TableAsync(string dbName)
        {
            var model = await Host.Services.GetRequiredService<IQueryIntentExecutor>().GetModelAsync(EndpointPath);
            return model.GetTableFromDbName(dbName);
        }

        private static string GraphQlColumn(IDbTable table, string dbColumn) =>
            table.ColumnLookup.TryGetValue(dbColumn, out var column) ? column.GraphQlName : dbColumn;

        /// <summary>
        /// Renders the kit's GraphQL-shaped filter dictionary (DB column names) as GraphQL literal
        /// text against the table's GraphQL names.
        /// </summary>
        private static string RenderFilter(IDbTable table, IReadOnlyDictionary<string, object?> filter)
        {
            var parts = filter.Select(entry =>
            {
                var name = GraphQlColumn(table, entry.Key);
                if (entry.Value is IReadOnlyDictionary<string, object?> operators)
                    return $"{name}: {{ {string.Join(", ", operators.Select(o => $"{o.Key}: {RenderValue(o.Value)}"))} }}";
                return $"{name}: {{ _eq: {RenderValue(entry.Value)} }}";
            });
            return $"{{ {string.Join(", ", parts)} }}";
        }

        private static string RenderValue(object? value) => value switch
        {
            null => "null",
            string text => JsonSerializer.Serialize(text),
            bool flag => flag ? "true" : "false",
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!,
        };

        /// <summary>
        /// Decodes the <c>{"data":{"&lt;table&gt;":{"data":[…]}}}</c> GraphQL body back into rows
        /// keyed by DB column name, which is the vocabulary the kit's facts assert in.
        /// </summary>
        private static IReadOnlyList<IReadOnlyDictionary<string, object?>> DecodeRows(byte[] payload, IDbTable table)
        {
            if (payload.Length == 0)
                return Array.Empty<IReadOnlyDictionary<string, object?>>();

            using var document = JsonDocument.Parse(payload);
            if (!document.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty(table.GraphQlName, out var paged)
                || paged.ValueKind != JsonValueKind.Object
                || !paged.TryGetProperty("data", out var rows)
                || rows.ValueKind != JsonValueKind.Array)
                return Array.Empty<IReadOnlyDictionary<string, object?>>();

            var dbNameByGraphQl = table.Columns.ToDictionary(
                c => c.GraphQlName, c => c.ColumnName, StringComparer.OrdinalIgnoreCase);

            return rows.EnumerateArray().Select(row =>
            {
                var decoded = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in row.EnumerateObject())
                {
                    var name = dbNameByGraphQl.TryGetValue(property.Name, out var dbName) ? dbName : property.Name;
                    decoded[name] = property.Value.ValueKind switch
                    {
                        JsonValueKind.Null => null,
                        JsonValueKind.Number => property.Value.TryGetInt64(out var i) ? i : property.Value.GetDouble(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => property.Value.GetString(),
                    };
                }
                return (IReadOnlyDictionary<string, object?>)decoded;
            }).ToArray();
        }

        /// <summary>
        /// A variable-carrying paged query must execute over the binary wire. The
        /// middleware once parsed VariablesJson with bare System.Text.Json, handing
        /// GraphQL.NET JsonElement values it cannot coerce ("Unable to convert
        /// '(object)' to 'Int'") — every grid read the UI's binary toggle routes
        /// (all carry $sort/$limit/$offset) failed, while variable-less queries
        /// passed, so no conformance fact tripped. Variables must go through the
        /// registered GraphQL serializer exactly as the HTTP frontend's do.
        /// </summary>
        [Fact]
        public async Task VariableCarryingPagedQuery_ExecutesOverTheBinaryWire()
        {
            var table = await TableAsync("orders");
            var query = $"query Page($sort: [{table.GraphQlName}SortEnum!], $limit: Int, $offset: Int) " +
                        $"{{ {table.GraphQlName}(sort: $sort limit: $limit offset: $offset) {{ total data {{ id }} }} }}";

            // orders is tenant-scoped in the kit fixture; tenant-a owns rows 1, 2
            // and soft-deleted 4, so the visible window is deterministic.
            var payload = await SendAsync(
                BifrostMessageType.Query, query, TenantPrincipal("user-1", "tenant-a"),
                variablesJson: """{"sort":["id_desc"],"limit":2,"offset":0}""");

            using var document = JsonDocument.Parse(payload);
            var paged = document.RootElement.GetProperty("data").GetProperty(table.GraphQlName);
            paged.GetProperty("total").GetInt32().Should().BeGreaterThan(1);
            var ids = paged.GetProperty("data").EnumerateArray()
                .Select(r => r.GetProperty("id").GetInt64()).ToArray();
            ids.Should().HaveCount(2);
            ids.Should().BeInDescendingOrder("the $sort variable must actually reach the executor");
        }

        /// <summary>
        /// A result payload of at least 16 KiB leaves the server as two fragments of one WebSocket
        /// message: the envelope (every field but the payload bytes), then the payload itself, so
        /// the payload is never copied into a frame-sized array. The client must read one message
        /// whose bytes decode to the full result. 1500 aliased __typename fields give a ~30 KiB
        /// payload without depending on fixture data, and stay under the 64 KiB chunk threshold.
        /// </summary>
        [Fact]
        public async Task LargeResult_ArrivesAsOneFragmentedMessage_ThatDecodesWhole()
        {
            const int aliasCount = 1500;
            var query = "{ " + string.Join(" ", Enumerable.Range(0, aliasCount).Select(i => $"a{i}: __typename")) + " }";

            var client = Host.GetTestServer().CreateWebSocketClient();
            var uri = new UriBuilder(Host.GetTestServer().BaseAddress) { Scheme = "ws", Path = SocketPath }.Uri;
            using var socket = await client.ConnectAsync(uri, CancellationToken.None);
            var request = new BifrostMessage { RequestId = 1, Type = BifrostMessageType.Query, Query = query };
            await socket.SendAsync(request.ToBytes(), WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);

            using var message = new MemoryStream();
            var buffer = new byte[8 * 1024];
            WebSocketReceiveResult received;
            do
            {
                received = await socket.ReceiveAsync(buffer, CancellationToken.None);
                message.Write(buffer, 0, received.Count);
            } while (!received.EndOfMessage);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);

            var response = BifrostMessage.FromBytes(message.ToArray());
            response.Type.Should().Be(BifrostMessageType.Result);
            response.Errors.Should().BeEmpty();
            response.Payload.Length.Should().BeInRange(16 * 1024, ChunkSender.DefaultChunkThreshold,
                "the payload must take the fragmented send path without being chunked");
            using var document = JsonDocument.Parse(response.Payload);
            var data = document.RootElement.GetProperty("data");
            data.EnumerateObject().Should().HaveCount(aliasCount);
            var rootTypeName = data.GetProperty("a0").GetString();
            rootTypeName.Should().NotBeNullOrEmpty();
            data.EnumerateObject().Should().AllSatisfy(p => p.Value.GetString().Should().Be(rootTypeName));
        }

        // ---- principal transport over the upgrade request -------------------

        private static string EncodePrincipal(ClaimsPrincipal principal) =>
            Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
                principal.Claims.Select(c => new[] { c.Type, c.Value }).ToArray()));

        private static ClaimsPrincipal DecodePrincipal(string header)
        {
            var claims = JsonSerializer.Deserialize<string[][]>(Convert.FromBase64String(header))!
                .Select(pair => new Claim(pair[0], pair[1]));
            return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "test"));
        }
    }
}
