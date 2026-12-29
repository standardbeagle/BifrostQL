using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.IO.Pipelines;
using Xunit;

namespace BifrostQL.Mcp.Test
{
    /// <summary>
    /// End-to-end tests for <c>bifrost_aggregate</c> and <c>bifrost_search</c>
    /// over the real SDK client/server pair and the real intent-executor
    /// pipeline, with the tenant and soft-delete filter transformers active and
    /// a tenant-A user context — so every aggregate value and search hit doubles
    /// as an assertion that the security seam scopes protocol-adapter traffic.
    ///
    /// Fixture data: customers(2: 'Acme Corp', 'Globex') → orders(5: three live
    /// tenant-A ['open' 10.5 + 'open' 20 + 'closed' 5], one soft-deleted
    /// tenant-A ['open' 100, name contains 'acme'], one live tenant-B ['open'
    /// 999, name contains 'acme']) → order_items(120 distinct SKUs, 8 of them
    /// containing 'acme'). Plus documents(7: six single-column 'zephyr' title
    /// matches at ids 1-6 and one two-column 'zephyr' title+body match at id 7)
    /// to exercise relevance ranking against the per-table cap. Plus secrets(1),
    /// guarded by an auto-filter on a claim the contexts never carry, to prove
    /// the search skips an auto-filtered table fail-closed rather than erroring.
    /// </summary>
    public sealed class McpAggregateSearchTests : IAsyncLifetime
    {
        private const string EndpointPath = "/graphql";

        private readonly string _connString =
            $"Data Source=mcpagg_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

        private SqliteConnection _keepAlive = null!;
        private IHost _host = null!;
        private McpServer _server = null!;
        private Task _serverRun = null!;
        private McpClient _client = null!;
        private readonly CancellationTokenSource _serverStop = new();

        public async ValueTask InitializeAsync()
        {
            _keepAlive = new SqliteConnection(_connString);
            await _keepAlive.OpenAsync();
            var statements = new List<string>
            {
                "CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL)",
                """
                CREATE TABLE orders (
                    id INTEGER PRIMARY KEY,
                    customer_id INTEGER NOT NULL REFERENCES customers(id),
                    tenant_id TEXT NOT NULL,
                    name TEXT NOT NULL,
                    status TEXT NOT NULL,
                    total REAL NOT NULL,
                    deleted_at TEXT NULL
                )
                """,
                """
                CREATE TABLE order_items (
                    id INTEGER PRIMARY KEY,
                    order_id INTEGER NOT NULL REFERENCES orders(id),
                    sku TEXT NOT NULL
                )
                """,
                "INSERT INTO customers(id, name) VALUES (1, 'Acme Corp'), (2, 'Globex')",
                """
                INSERT INTO orders(id, customer_id, tenant_id, name, status, total, deleted_at) VALUES
                    (1, 1, 'A', 'acme order one', 'open', 10.5, NULL),
                    (2, 1, 'A', 'acme order two', 'open', 20.0, NULL),
                    (3, 1, 'A', 'plain order', 'closed', 5.0, NULL),
                    (4, 2, 'A', 'acme deleted order', 'open', 100.0, '2026-01-01'),
                    (5, 2, 'B', 'acme foreign order', 'open', 999.0, NULL)
                """,
                // documents: two string columns so a row's match count can vary,
                // seeded so the only two-column ('zephyr' in title AND body) match
                // sits at the highest primary key. Under a fetch-then-rank cap of 5
                // this row is fetched before ranking; a truncate-then-rank cap would
                // discard it in favour of the five smaller-PK single-column matches.
                "CREATE TABLE documents (id INTEGER PRIMARY KEY, title TEXT NOT NULL, body TEXT NOT NULL)",
                """
                INSERT INTO documents(id, title, body) VALUES
                    (1, 'zephyr alpha', 'unrelated'),
                    (2, 'zephyr bravo', 'unrelated'),
                    (3, 'zephyr charlie', 'unrelated'),
                    (4, 'zephyr delta', 'unrelated'),
                    (5, 'zephyr echo', 'unrelated'),
                    (6, 'zephyr foxtrot', 'unrelated'),
                    (7, 'zephyr golf', 'zephyr in the body too')
                """,
                // secrets: guarded by an auto-filter on a claim the test contexts
                // never carry, so every read is denied. Its sole 'quokka' row
                // exists only to prove the search skips an auto-filtered table
                // (fail-closed) instead of failing the whole call.
                "CREATE TABLE secrets (id INTEGER PRIMARY KEY, label TEXT NOT NULL, owner_id TEXT NOT NULL)",
                "INSERT INTO secrets(id, label, owner_id) VALUES (1, 'quokka secret', 'someone')",
            };
            // 120 distinct SKUs (exceeds the 100-group aggregate cap); 8 contain
            // 'acme' (exceeds the per-table search cap of 5).
            for (var i = 1; i <= 120; i++)
            {
                var sku = i <= 8 ? $"acme-part-{i:000}" : $"SKU-{i:000}";
                statements.Add($"INSERT INTO order_items(id, order_id, sku) VALUES ({i}, 1, '{sku}')");
            }
            foreach (var sql in statements)
            {
                await using var cmd = new SqliteCommand(sql, _keepAlive);
                await cmd.ExecuteNonQueryAsync();
            }

            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            var builder = new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddBifrostEndpoints(o =>
                    {
                        o.AddEndpoint(e =>
                        {
                            e.ConnectionString = _connString;
                            e.Provider = "sqlite";
                            e.Path = EndpointPath;
                            e.Metadata = new[]
                            {
                                "*.orders { tenant-filter: tenant_id; soft-delete: deleted_at }",
                                "*.secrets { auto-filter: owner_id:owner_claim }",
                            };
                            e.DisableAuth = true;
                        });
                    });
                });
                web.Configure(_ => { });
            });
            _host = await builder.StartAsync();

            var executor = _host.Services.GetRequiredService<IQueryIntentExecutor>();
            var options = BifrostMcpServerFactory.CreateServerOptions(
                executor,
                userContextProvider: () => new Dictionary<string, object?> { ["tenant_id"] = "A" });

            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            var transport = new StreamServerTransport(
                clientToServer.Reader.AsStream(),
                serverToClient.Writer.AsStream(),
                serverName: "BifrostQL-aggregate-search-test");
            _server = McpServer.Create(transport, options, loggerFactory: null, serviceProvider: null);
            _serverRun = _server.RunAsync(_serverStop.Token);

            _client = await McpClient.CreateAsync(new StreamClientTransport(
                serverInput: clientToServer.Writer.AsStream(),
                serverOutput: serverToClient.Reader.AsStream()));
        }

        public async ValueTask DisposeAsync()
        {
            await _client.DisposeAsync();
            await _serverStop.CancelAsync();
            try
            {
                await _serverRun;
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown path for a stream-transport session.
            }
            await _server.DisposeAsync();
            await _host.StopAsync();
            _host.Dispose();
            await _keepAlive.DisposeAsync();
            _serverStop.Dispose();
        }

        private async Task<JsonElement> CallOk(string tool, Dictionary<string, object?> args)
        {
            var result = await _client.CallToolAsync(tool, args);
            result.IsError.Should().NotBeTrue(
                $"tool {tool} should succeed but returned: {result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text}");
            result.StructuredContent.Should().NotBeNull();
            return result.StructuredContent!.Value;
        }

        private async Task<string> CallError(string tool, Dictionary<string, object?> args)
        {
            var result = await _client.CallToolAsync(tool, args);
            result.IsError.Should().BeTrue($"tool {tool} should fail with a prompt-style error");
            return result.Content.OfType<TextContentBlock>().Single().Text;
        }

        // ---- bifrost_aggregate --------------------------------------------------

        [Fact]
        public async Task Aggregate_GroupByStatusWithCountAndSum_ScopesToTenantAndHidesSoftDeleted()
        {
            var payload = await CallOk("bifrost_aggregate", new()
            {
                ["table"] = "orders",
                ["groupBy"] = new[] { "status" },
                ["measures"] = new object[]
                {
                    new Dictionary<string, object?> { ["fn"] = "count" },
                    new Dictionary<string, object?> { ["fn"] = "sum", ["column"] = "total" },
                },
            });

            payload.GetProperty("table").GetString().Should().Be("orders");
            payload.GetProperty("returnedCount").GetInt32().Should().Be(2);
            payload.GetProperty("truncated").GetBoolean().Should().BeFalse();
            var groups = payload.GetProperty("groups").EnumerateArray()
                .ToDictionary(
                    g => g.GetProperty("group").GetProperty("status").GetString()!,
                    g => g.GetProperty("measures"));

            // Tenant B's 999 and the soft-deleted 100 must never enter the sums:
            // the transformer filters constrain rows BEFORE grouping.
            groups["open"].GetProperty("count").GetInt32().Should().Be(2);
            groups["open"].GetProperty("sum_total").GetDouble().Should().Be(30.5);
            groups["closed"].GetProperty("count").GetInt32().Should().Be(1);
            groups["closed"].GetProperty("sum_total").GetDouble().Should().Be(5.0);
        }

        [Fact]
        public async Task Aggregate_NoGroupBy_ReturnsOneWholeTableGroup()
        {
            var payload = await CallOk("bifrost_aggregate", new()
            {
                ["table"] = "orders",
                ["measures"] = new object[]
                {
                    new Dictionary<string, object?> { ["fn"] = "count" },
                    new Dictionary<string, object?> { ["fn"] = "avg", ["column"] = "total" },
                    new Dictionary<string, object?> { ["fn"] = "max", ["column"] = "total" },
                },
            });

            var group = payload.GetProperty("groups").EnumerateArray().Single();
            group.GetProperty("group").EnumerateObject().Should().BeEmpty();
            group.GetProperty("measures").GetProperty("count").GetInt32().Should().Be(3);
            group.GetProperty("measures").GetProperty("avg_total").GetDouble()
                .Should().BeApproximately((10.5 + 20.0 + 5.0) / 3, 1e-9);
            // max is 20, not 999 (tenant B) and not 100 (soft-deleted).
            group.GetProperty("measures").GetProperty("max_total").GetDouble().Should().Be(20.0);
        }

        [Fact]
        public async Task Aggregate_WithFilter_ConstrainsRowsBeforeGrouping()
        {
            var payload = await CallOk("bifrost_aggregate", new()
            {
                ["table"] = "orders",
                ["groupBy"] = new[] { "status" },
                ["measures"] = new object[] { new Dictionary<string, object?> { ["fn"] = "count" } },
                ["filter"] = new Dictionary<string, object?>
                {
                    ["total"] = new Dictionary<string, object?> { ["_gte"] = 10 },
                },
            });

            var group = payload.GetProperty("groups").EnumerateArray().Single();
            group.GetProperty("group").GetProperty("status").GetString().Should().Be("open");
            group.GetProperty("measures").GetProperty("count").GetInt32().Should().Be(2);
        }

        [Fact]
        public async Task Aggregate_HighCardinalityGroupBy_TruncatesAtCapWithSteeringMessage()
        {
            var payload = await CallOk("bifrost_aggregate", new()
            {
                ["table"] = "order_items",
                ["groupBy"] = new[] { "sku" },
                ["measures"] = new object[] { new Dictionary<string, object?> { ["fn"] = "count" } },
            });

            payload.GetProperty("returnedCount").GetInt32().Should().Be(100);
            payload.GetProperty("groups").GetArrayLength().Should().Be(100);
            payload.GetProperty("truncated").GetBoolean().Should().BeTrue(
                "a truncated aggregate must say so — a silent partial reads as the whole answer");
            payload.GetProperty("message").GetString().Should()
                .Contain("100").And.Contain("filter");
            // The cap is enforced by the QUERY, so the server never materializes
            // (nor reports) the full group count of a high-cardinality groupBy.
            payload.TryGetProperty("groupCount", out _).Should().BeFalse(
                "the total group count cannot be known without the unbounded read this cap prevents");

            // Which 100 groups come back proves WHERE the cap ran. Ordered by the
            // group key, 'SKU-*' sorts before 'acme-part-*', so a query-level cap
            // returns SKU-009..SKU-108 and no acme SKU; truncating the materialized
            // rows instead would keep insertion order and start with acme-part-001.
            var skus = payload.GetProperty("groups").EnumerateArray()
                .Select(g => g.GetProperty("group").GetProperty("sku").GetString()!).ToList();
            skus.Should().BeInAscendingOrder();
            skus.Should().Contain("SKU-108").And.NotContain("acme-part-001");
        }

        [Fact]
        public async Task Aggregate_SumOnNonNumericColumn_PromptsWithTheNumericColumns()
        {
            var text = await CallError("bifrost_aggregate", new()
            {
                ["table"] = "orders",
                ["measures"] = new object[]
                {
                    new Dictionary<string, object?> { ["fn"] = "sum", ["column"] = "name" },
                },
            });

            text.Should().Contain("'name'").And.Contain("not numeric")
                .And.Contain("total", "the prompt must list the numeric columns to steer the agent");
        }

        [Fact]
        public async Task Aggregate_CountWithColumn_PromptsToOmitTheColumn()
        {
            var text = await CallError("bifrost_aggregate", new()
            {
                ["table"] = "orders",
                ["measures"] = new object[]
                {
                    new Dictionary<string, object?> { ["fn"] = "count", ["column"] = "total" },
                },
            });

            text.Should().Contain("count").And.Contain("omit 'column'");
        }

        [Fact]
        public async Task Aggregate_UnknownGroupByColumn_PromptsWithDidYouMean()
        {
            var text = await CallError("bifrost_aggregate", new()
            {
                ["table"] = "orders",
                ["groupBy"] = new[] { "statis" },
                ["measures"] = new object[] { new Dictionary<string, object?> { ["fn"] = "count" } },
            });

            text.Should().Contain("Unknown column 'statis'").And.Contain("Did you mean 'status'?");
        }

        [Fact]
        public async Task Aggregate_MissingMeasures_Prompts()
        {
            var text = await CallError("bifrost_aggregate", new() { ["table"] = "orders" });
            text.Should().Contain("measures").And.Contain("count");
        }

        // ---- bifrost_search -----------------------------------------------------

        [Fact]
        public async Task Search_HitsAcrossTables_WithoutCrossTenantOrSoftDeletedLeaks()
        {
            var payload = await CallOk("bifrost_search", new() { ["term"] = "acme" });

            var totals = payload.GetProperty("tables").EnumerateArray()
                .ToDictionary(
                    t => t.GetProperty("table").GetString()!,
                    t => t.GetProperty("totalMatches").GetInt32());
            totals.Should().BeEquivalentTo(new Dictionary<string, int>
            {
                // orders: 2 live tenant-A matches only — never the soft-deleted
                // 'acme deleted order' (id 4) or tenant-B 'acme foreign order' (id 5).
                ["customers"] = 1,
                ["orders"] = 2,
                ["order_items"] = 8,
            });

            var results = payload.GetProperty("results").EnumerateArray().ToList();
            var orderIds = results
                .Where(r => r.GetProperty("table").GetString() == "orders")
                .Select(r => r.GetProperty("id")[0].GetInt64());
            orderIds.Should().BeEquivalentTo(new[] { 1L, 2L });

            var customer = results.Single(r => r.GetProperty("table").GetString() == "customers");
            customer.GetProperty("displayName").GetString().Should().Be("Acme Corp");
            customer.GetProperty("matchedColumns").EnumerateArray()
                .Select(c => c.GetString()).Should().Equal("name");
        }

        [Fact]
        public async Task Search_PerTableCap_TruncatesWithTotalsAndSteeringMessage()
        {
            var payload = await CallOk("bifrost_search", new()
            {
                ["term"] = "acme",
                ["tables"] = new[] { "order_items" },
            });

            var itemTotals = payload.GetProperty("tables").EnumerateArray().Single();
            itemTotals.GetProperty("totalMatches").GetInt32().Should().Be(8);
            itemTotals.GetProperty("returned").GetInt32().Should().Be(5);
            payload.GetProperty("results").GetArrayLength().Should().Be(5);
            payload.GetProperty("results").EnumerateArray()
                .Should().OnlyContain(r => r.GetProperty("table").GetString() == "order_items");
            payload.GetProperty("message").GetString().Should()
                .Contain("_contains").And.Contain("bifrost_query");
        }

        [Fact]
        public async Task Search_ExplicitTables_RestrictsTheSweep()
        {
            var payload = await CallOk("bifrost_search", new()
            {
                ["term"] = "acme",
                ["tables"] = new[] { "customers" },
            });

            payload.GetProperty("results").EnumerateArray()
                .Should().OnlyContain(r => r.GetProperty("table").GetString() == "customers");
            payload.GetProperty("tables").GetArrayLength().Should().Be(1);
        }

        /// <summary>
        /// Ranking must run over the fetched candidate set, not a PK-truncated
        /// slice. The sole two-column match (documents id 7) carries the largest
        /// primary key, so a cap that truncated by PK <em>before</em> ranking would
        /// fetch only ids 1-5 and discard the most relevant row. With fetch-then-
        /// rank it leads the results even though five smaller-PK rows also matched.
        /// </summary>
        [Fact]
        public async Task Search_RanksHigherRelevanceRowAboveThePerTableCap()
        {
            var payload = await CallOk("bifrost_search", new()
            {
                ["term"] = "zephyr",
                ["tables"] = new[] { "documents" },
            });

            var totals = payload.GetProperty("tables").EnumerateArray().Single();
            totals.GetProperty("totalMatches").GetInt32().Should().Be(7);
            totals.GetProperty("returned").GetInt32().Should().Be(5);

            var results = payload.GetProperty("results").EnumerateArray().ToList();
            results.Should().HaveCount(5);

            // The two-column match is the highest-relevance row and must lead,
            // despite its primary key exceeding the five single-column matches'.
            var top = results[0];
            top.GetProperty("id")[0].GetInt64().Should().Be(7);
            top.GetProperty("matchedColumns").EnumerateArray()
                .Select(c => c.GetString()).Should().BeEquivalentTo("title", "body");
            results.Select(r => r.GetProperty("id")[0].GetInt64())
                .Should().Contain(7L, "the ranking cap must not discard the most relevant match");
        }

        /// <summary>
        /// Fail-closed skipping must cover every authorization filter, not just
        /// tenant scoping. The secrets table is auto-filtered on a claim absent
        /// from the caller context, so its read is denied — the search must drop
        /// the table and return an empty result, not fail the whole call. Regresses
        /// the narrowed catch omitting AutoFilterTransformer's denial signal.
        /// </summary>
        [Fact]
        public async Task Search_AutoFilterTableWithoutClaim_IsSkippedNotFailed()
        {
            var payload = await CallOk("bifrost_search", new()
            {
                ["term"] = "quokka",
                ["tables"] = new[] { "secrets" },
            });

            payload.GetProperty("results").GetArrayLength().Should().Be(0);
            payload.GetProperty("tables").GetArrayLength().Should().Be(0);
        }

        [Fact]
        public async Task Search_TermTooShort_Prompts()
        {
            var text = await CallError("bifrost_search", new() { ["term"] = "a" });
            text.Should().Contain("at least 2 characters");
        }

        [Fact]
        public async Task Search_UnknownTable_PromptsWithDidYouMean()
        {
            var text = await CallError("bifrost_search", new()
            {
                ["term"] = "acme",
                ["tables"] = new[] { "ordrs" },
            });

            text.Should().Contain("Unknown table 'ordrs'").And.Contain("Did you mean 'orders'?");
        }

        /// <summary>
        /// A caller with no tenant context cannot read tenant-filtered tables at
        /// all; the search must skip them silently (fail-closed, no error entry
        /// that would advertise unreachable data) while still searching the rest.
        /// </summary>
        [Fact]
        public async Task Search_WithoutTenantContext_SilentlySkipsTenantFilteredTables()
        {
            var executor = _host.Services.GetRequiredService<IQueryIntentExecutor>();
            // Default user-context provider: empty — no tenant identity.
            var options = BifrostMcpServerFactory.CreateServerOptions(executor);

            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            var transport = new StreamServerTransport(
                clientToServer.Reader.AsStream(),
                serverToClient.Writer.AsStream(),
                serverName: "BifrostQL-no-tenant-test");
            await using var server = McpServer.Create(transport, options, loggerFactory: null, serviceProvider: null);
            using var stop = new CancellationTokenSource();
            var run = server.RunAsync(stop.Token);
            var client = await McpClient.CreateAsync(new StreamClientTransport(
                serverInput: clientToServer.Writer.AsStream(),
                serverOutput: serverToClient.Reader.AsStream()));
            try
            {
                var result = await client.CallToolAsync("bifrost_search",
                    new Dictionary<string, object?> { ["term"] = "acme" });

                result.IsError.Should().NotBeTrue();
                var payload = result.StructuredContent!.Value;
                payload.GetProperty("tables").EnumerateArray()
                    .Select(t => t.GetProperty("table").GetString())
                    .Should().BeEquivalentTo("customers", "order_items");
                payload.GetProperty("results").EnumerateArray()
                    .Should().OnlyContain(r => r.GetProperty("table").GetString() != "orders");
            }
            finally
            {
                await client.DisposeAsync();
                await stop.CancelAsync();
                try
                {
                    await run;
                }
                catch (OperationCanceledException)
                {
                    // Normal shutdown path for a stream-transport session.
                }
            }
        }

        /// <summary>
        /// The tool promises a case-insensitive match, but on PostgreSQL (case-sensitive LIKE)
        /// a <c>_contains</c> predicate drops "Acme Corp" for "ACME" before the in-memory ranker
        /// ever sees it. SQLite's LIKE already ignores ASCII case, so the fact pins the operator
        /// every per-table intent carries.
        /// </summary>
        [Fact]
        public async Task Search_PushesCaseInsensitiveContains()
        {
            var recording = new RecordingQueryExecutor(_host.Services.GetRequiredService<IQueryIntentExecutor>());
            var options = BifrostMcpServerFactory.CreateServerOptions(
                recording,
                userContextProvider: () => new Dictionary<string, object?> { ["tenant_id"] = "A" });

            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            var transport = new StreamServerTransport(
                clientToServer.Reader.AsStream(),
                serverToClient.Writer.AsStream(),
                serverName: "BifrostQL-icontains-test");
            await using var server = McpServer.Create(transport, options, loggerFactory: null, serviceProvider: null);
            using var stop = new CancellationTokenSource();
            var run = server.RunAsync(stop.Token);
            var client = await McpClient.CreateAsync(new StreamClientTransport(
                serverInput: clientToServer.Writer.AsStream(),
                serverOutput: serverToClient.Reader.AsStream()));
            try
            {
                var result = await client.CallToolAsync("bifrost_search",
                    new Dictionary<string, object?> { ["term"] = "ACME", ["tables"] = new[] { "customers" } });
                result.IsError.Should().NotBeTrue();

                var ops = recording.Intents.SelectMany(i => Operators(i.Query.Filter)).Distinct().ToList();
                ops.Should().Equal(BifrostQL.Core.QueryModel.FilterOperators.IContains);
            }
            finally
            {
                await client.DisposeAsync();
                await stop.CancelAsync();
                try
                {
                    await run;
                }
                catch (OperationCanceledException)
                {
                    // Normal shutdown path for a stream-transport session.
                }
            }
        }

        private static IEnumerable<string> Operators(BifrostQL.Core.QueryModel.TableFilter? filter)
        {
            if (filter is null)
                yield break;
            if (filter.Next is { Next: null } leaf)
                yield return leaf.RelationName;
            foreach (var op in Operators(filter.Next is { Next: not null } ? filter.Next : null)) yield return op;
            foreach (var child in filter.And.Concat(filter.Or))
                foreach (var op in Operators(child)) yield return op;
        }

        private sealed class RecordingQueryExecutor(IQueryIntentExecutor inner) : IQueryIntentExecutor
        {
            public List<QueryIntent> Intents { get; } = new();
            public Task<IDbModel> GetModelAsync(string? endpoint = null) => inner.GetModelAsync(endpoint);
            public Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default)
            {
                lock (Intents) Intents.Add(intent);
                return inner.ExecuteAsync(intent, cancellationToken);
            }
        }
    }
}
