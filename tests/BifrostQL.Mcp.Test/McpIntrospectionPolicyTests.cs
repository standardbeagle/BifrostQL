using System.IO.Pipelines;
using System.Security.Claims;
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
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace BifrostQL.Mcp.Test
{
    /// <summary>
    /// protocol-adapter-security invariant 4 for the MCP introspection surface: the
    /// schema tools (<c>bifrost_schema_overview</c>, <c>bifrost_describe_table</c>) and
    /// the <c>bifrost://schema/…</c> resources must be filtered by the SAME evaluator the
    /// data path calls, fail-closed.
    ///
    /// <para>The pre-existing schema fixtures were vacuous for this: every table in them
    /// carried no policy metadata, so a completely unfiltered surface satisfied them, and
    /// none exercised an unauthenticated caller against restricted data. The fixture here
    /// is built so the bug can manifest — an ANONYMOUS caller (the default FailClosed
    /// posture: no bearer, empty user context) against BOTH a table-level read denial and
    /// a column-level read denial, plus an admin caller to prove the filter is a real
    /// policy check rather than a blanket hide.</para>
    /// </summary>
    public sealed class McpIntrospectionPolicyTests : IAsyncLifetime
    {
        private const string EndpointPath = "/graphql";

        private readonly string _connString =
            $"mcppolicy_{Guid.NewGuid():N}";

        private SqliteConnection _keepAlive = null!;
        private IHost _host = null!;
        private IQueryIntentExecutor _executor = null!;
        private IBifrostAuthContextFactory _factory = null!;

        public async ValueTask InitializeAsync()
        {
            var connectionString = $"Data Source={_connString};Mode=Memory;Cache=Shared";
            _keepAlive = new SqliteConnection(connectionString);
            await _keepAlive.OpenAsync();
            foreach (var sql in new[]
            {
                """
                CREATE TABLE customers (
                    id INTEGER PRIMARY KEY,
                    name TEXT NOT NULL
                )
                """,
                // Table-level read grant is role-bracketed: anonymous is denied, admin is granted.
                """
                CREATE TABLE ledger_entries (
                    id INTEGER PRIMARY KEY,
                    customer_id INTEGER NOT NULL REFERENCES customers(id),
                    amount TEXT NOT NULL
                )
                """,
                // Column-level read denial on an otherwise READABLE table: the evaluator
                // treats any policy metadata as opt-in lockdown, so 'policy-actions: read'
                // is required for the table itself to stay visible — otherwise this fixture
                // would prove table-level denial twice and never exercise the column rule.
                """
                CREATE TABLE staff (
                    id INTEGER PRIMARY KEY,
                    name TEXT NOT NULL,
                    ssn TEXT NOT NULL
                )
                """,
                "INSERT INTO customers(id, name) VALUES (1, 'Acme')",
                "INSERT INTO ledger_entries(id, customer_id, amount) VALUES (1, 1, '9.99')",
                "INSERT INTO staff(id, name, ssn) VALUES (1, 'Ann', '000-00-0001'), (2, 'Ben', '000-00-0002')",
            })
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
                            e.ConnectionString = connectionString;
                            e.Provider = "sqlite";
                            e.Path = EndpointPath;
                            e.Metadata = new[]
                            {
                                ":root { policy-admin-role: admin }",
                                 "*.ledger_entries { policy-actions: read[ledger.read], create }",
                                "*.staff { policy-actions: read; policy-read-deny: ssn }",
                            };
                            e.DisableAuth = true;
                        });
                    });
                });
                web.Configure(_ => { });
            });
            _host = await builder.StartAsync();
            _executor = _host.Services.GetRequiredService<IQueryIntentExecutor>();
            _factory = _host.Services.GetRequiredService<IBifrostAuthContextFactory>();
        }

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync();
            _host.Dispose();
            await _keepAlive.DisposeAsync();
        }

        // ---- anonymous caller (default FailClosed posture) --------------------

        [Fact]
        public async Task Anonymous_SchemaOverview_OmitsReadDeniedTableAndReadDeniedColumn()
        {
            await WithClientAsync(AnonymousProvider(), async client =>
            {
                var payload = (await CallAsync(client, "bifrost_schema_overview",
                    new Dictionary<string, object?> { ["detail"] = "full" })).StructuredContent!.Value;

                var tables = payload.GetProperty("tables").EnumerateArray()
                    .ToDictionary(t => t.GetProperty("name").GetString()!);

                tables.Keys.Should().BeEquivalentTo(new[] { "customers", "staff" },
                    "a table the caller cannot SELECT must not appear in introspection at all");
                payload.GetProperty("tableCount").GetInt32().Should().Be(2,
                    "the count must describe the caller's visible schema, not the model");

                tables["staff"].GetProperty("columns").EnumerateArray()
                    .Select(c => c.GetString()!)
                    .Should().NotContain(c => c.StartsWith("ssn:"),
                        "a read-denied column must not be named in introspection");
                tables["staff"].GetProperty("columnCount").GetInt32().Should().Be(2);
            });
        }

        [Fact]
        public async Task Anonymous_SchemaOverview_DropsRelationshipEdgesPointingAtAHiddenTable()
        {
            await WithClientAsync(AnonymousProvider(), async client =>
            {
                var payload = (await CallAsync(client, "bifrost_schema_overview",
                    new Dictionary<string, object?> { ["detail"] = "summary" })).StructuredContent!.Value;

                var customers = payload.GetProperty("tables").EnumerateArray()
                    .Single(t => t.GetProperty("name").GetString() == "customers");

                customers.GetProperty("referencedBy").EnumerateArray().Select(e => e.GetString()!)
                    .Should().NotContain(e => e.Contains("ledger_entries"),
                        "an edge is a two-ended fact: publishing it would disclose the hidden table's " +
                        "name and key columns through the visible table's metadata");
            });
        }

        [Fact]
        public async Task Anonymous_DescribeTable_ReadDeniedTable_IsIndistinguishableFromNonExistent()
        {
            await WithClientAsync(AnonymousProvider(), async client =>
            {
                var denied = await CallAsync(client, "bifrost_describe_table",
                    new Dictionary<string, object?> { ["table"] = "ledger_entries" });
                var missing = await CallAsync(client, "bifrost_describe_table",
                    new Dictionary<string, object?> { ["table"] = "no_such_table" });

                denied.IsError.Should().BeTrue();
                var deniedText = denied.Content.OfType<TextContentBlock>().Single().Text;
                var missingText = missing.Content.OfType<TextContentBlock>().Single().Text;

                deniedText.Should().Contain("Unknown table 'ledger_entries'");
                deniedText.Should().NotContain("ledger_entries.", "no column or key detail may leak");
                // Both answers list the SAME visible tables, so the response shape cannot
                // distinguish "denied" from "does not exist".
                deniedText.Should().Contain("Available tables: customers, staff.");
                missingText.Should().Contain("Available tables: customers, staff.");
            });
        }

        [Fact]
        public async Task Anonymous_DataTools_ReadDeniedTable_AreIndistinguishableFromNonExistent()
        {
            // bifrost_aggregate / bifrost_search / bifrost_row_context build column and key error
            // prompts off the resolved table BEFORE execution. Resolved against the raw model they
            // enumerated a read-denied table's numeric columns, string-column existence, and key
            // shape — an introspection oracle (invariant 4). They now resolve through the caller's
            // readable projection, so a denied table is "Unknown table", exactly as
            // bifrost_describe_table answers, and no column or key detail leaks.
            await WithClientAsync(AnonymousProvider(), async client =>
            {
                var calls = new[]
                {
                    ("bifrost_aggregate", new Dictionary<string, object?>
                        { ["table"] = "ledger_entries", ["measures"] = new Dictionary<string, object?> { ["count"] = true } }),
                    ("bifrost_search", new Dictionary<string, object?>
                        { ["term"] = "xyz", ["tables"] = new object?[] { "ledger_entries" } }),
                    ("bifrost_row_context", new Dictionary<string, object?>
                        { ["table"] = "ledger_entries", ["id"] = "1" }),
                };

                foreach (var (tool, args) in calls)
                {
                    var result = await CallAsync(client, tool, args);
                    result.IsError.Should().BeTrue($"{tool} on a read-denied table must fail");
                    var text = result.Content.OfType<TextContentBlock>().Single().Text;
                    text.Should().Contain("Unknown table 'ledger_entries'",
                        $"{tool} must answer a denied table exactly like a non-existent one");
                    // The denied table's columns and keys must not surface in the prompt.
                    text.Should().NotContain("customer_id").And.NotContain("amount")
                        .And.NotContain("ledger_entries.",
                            $"{tool} must not disclose the denied table's column or key detail");
                }
            });
        }

        [Fact]
        public async Task Anonymous_Aggregate_ReadDeniedColumn_OnReadableTable_IsIndistinguishableFromNonExistent()
        {
            // staff is READABLE but its ssn column is read-denied. An aggregate measure on ssn must
            // be "Unknown column" — a denied column is indistinguishable from a non-existent one —
            // and the suggestion names only readable columns (invariant 4), never ssn.
            await WithClientAsync(AnonymousProvider(), async client =>
            {
                var result = await CallAsync(client, "bifrost_aggregate", new Dictionary<string, object?>
                {
                    ["table"] = "staff",
                    ["measures"] = new object?[]
                    {
                        new Dictionary<string, object?> { ["fn"] = "sum", ["column"] = "ssn" },
                    },
                });

                result.IsError.Should().BeTrue();
                var text = result.Content.OfType<TextContentBlock>().Single().Text;
                text.Should().Contain("Unknown column 'ssn'",
                    "a read-denied column is answered exactly like a non-existent one");
                text.Should().Contain("Available columns: id, name.",
                    "the suggestion must list only readable columns, never the denied ssn");
            });
        }

        [Fact]
        public async Task Anonymous_Aggregate_FilterOnReadDeniedColumn_IsIndistinguishableFromNonExistent()
        {
            // staff is READABLE but its ssn column is read-denied. A FILTER referencing ssn must be
            // "Unknown column" exactly like a measure or groupBy on it — otherwise the filter is a
            // column-existence oracle and a way to constrain results by the values of a hidden
            // column (invariant 4). The suggestion names only readable columns, never ssn.
            await WithClientAsync(AnonymousProvider(), async client =>
            {
                var result = await CallAsync(client, "bifrost_aggregate", new Dictionary<string, object?>
                {
                    ["table"] = "staff",
                    // A valid measure so compilation reaches the filter; the denied column is in the filter.
                    ["measures"] = new object?[]
                    {
                        new Dictionary<string, object?> { ["fn"] = "count" },
                    },
                    ["filter"] = new Dictionary<string, object?>
                    {
                        ["ssn"] = new Dictionary<string, object?> { ["_eq"] = "123-45-6789" },
                    },
                });

                result.IsError.Should().BeTrue();
                var text = result.Content.OfType<TextContentBlock>().Single().Text;
                text.Should().Contain("Unknown column 'ssn'",
                    "a read-denied column in a filter is answered exactly like a non-existent one");
                text.Should().Contain("Available columns: id, name.",
                    "the suggestion must list only readable columns, never the denied ssn");
            });
        }

        [Fact]
        public async Task Anonymous_Query_ReadDeniedTable_IsIndistinguishableFromNonExistent()
        {
            // bifrost_query was the ONE read tool left resolving against the raw model: a
            // read-denied table resolved, so its column/sort/filter prompts were built off it and
            // the denial surfaced as a different condition than a non-existent name. Its siblings
            // (aggregate/search/row_context) already answer "Unknown table" — invariant 9 wants the
            // SAME condition to carry the SAME shape across every op class of one seam.
            await WithClientAsync(AnonymousProvider(), async client =>
            {
                var denied = await CallAsync(client, "bifrost_query",
                    new Dictionary<string, object?> { ["table"] = "ledger_entries" });
                var missing = await CallAsync(client, "bifrost_query",
                    new Dictionary<string, object?> { ["table"] = "no_such_table" });

                denied.IsError.Should().BeTrue();
                var deniedText = denied.Content.OfType<TextContentBlock>().Single().Text;
                deniedText.Should().Contain("Unknown table 'ledger_entries'");
                deniedText.Should().Contain("Available tables: customers, staff.");
                deniedText.Should().NotContain("customer_id").And.NotContain("amount")
                    .And.NotContain("ledger_entries.",
                        "the denied table's column and key detail must not reach the prompt");
                missing.Content.OfType<TextContentBlock>().Single().Text
                    .Should().Contain("Available tables: customers, staff.");
            });
        }

        [Theory]
        [InlineData("fields")]
        [InlineData("sort")]
        [InlineData("filter")]
        public async Task Anonymous_Query_OnReadDeniedColumn_IsIndistinguishableFromNonExistent(string surface)
        {
            // staff is READABLE but its ssn column is read-denied. Every caller-supplied column
            // name on bifrost_query — projection, sort key, filter column — must answer "Unknown
            // column" and suggest only readable columns, exactly as the aggregate facts above
            // already pin. Listing ssn confirms the denied column exists (invariant 4).
            var args = new Dictionary<string, object?> { ["table"] = "staff" };
            switch (surface)
            {
                case "fields": args["fields"] = new object?[] { "ssn" }; break;
                case "sort": args["sort"] = new object?[] { "ssn_asc" }; break;
                default:
                    args["filter"] = new Dictionary<string, object?>
                    {
                        ["ssn"] = new Dictionary<string, object?> { ["_eq"] = "123-45-6789" },
                    };
                    break;
            }

            await WithClientAsync(AnonymousProvider(), async client =>
            {
                var result = await CallAsync(client, "bifrost_query", args);

                result.IsError.Should().BeTrue($"a read-denied column in '{surface}' must be refused");
                var text = result.Content.OfType<TextContentBlock>().Single().Text;
                text.Should().Contain("Unknown column 'ssn'",
                    "a read-denied column is answered exactly like a non-existent one");
                text.Should().Contain("Available columns: id, name.",
                    "the suggestion must list only readable columns, never the denied ssn");
            });
        }

        [Theory]
        [InlineData("bifrost_insert")]
        [InlineData("bifrost_update")]
        [InlineData("bifrost_delete")]
        public async Task Anonymous_WriteTools_UnknownTable_AnswerExactlyLikeTheReadTools(string tool)
        {
            // The write tools passed the caller's raw table string straight into MutationIntent, so
            // an unknown name reached DbModel.GetTableFromDbName and threw ArgumentOutOfRangeException
            // — outside the funnel's mapped condition set, hence a different wire shape than the read
            // tools give for the same condition (invariants 9/10). Resolving through ToolJson.ResolveTable
            // makes both op classes emit the IDENTICAL visibility-scoped prompt.
            await WithClientAsync(AnonymousProvider(), enableWrites: true, async client =>
            {
                var read = await CallAsync(client, "bifrost_query",
                    new Dictionary<string, object?> { ["table"] = "no_such_table" });
                var write = await CallAsync(client, tool, await client.TakenByAsync(tool, new Dictionary<string, object?>
                {
                    ["table"] = "no_such_table",
                    ["id"] = 1,
                    ["values"] = new Dictionary<string, object?> { ["name"] = "x" },
                    ["set"] = new Dictionary<string, object?> { ["name"] = "x" },
                }));

                write.IsError.Should().BeTrue($"{tool} on an unknown table must be a tool error, not a fault");
                write.Content.OfType<TextContentBlock>().Single().Text
                    .Should().Be(read.Content.OfType<TextContentBlock>().Single().Text,
                        "one condition, one wire shape across op classes");
            });
        }

        [Fact]
        public async Task Anonymous_DescribeTable_OmitsReadDeniedColumn()
        {
            await WithClientAsync(AnonymousProvider(), async client =>
            {
                var payload = (await CallAsync(client, "bifrost_describe_table",
                    new Dictionary<string, object?> { ["table"] = "staff" })).StructuredContent!.Value;

                payload.GetProperty("columns").EnumerateArray()
                    .Select(c => c.GetProperty("name").GetString()!)
                    .Should().BeEquivalentTo("id", "name");
            });
        }

        [Fact]
        public async Task Anonymous_Resources_HideTheReadDeniedTable_AndRefuseItsUri()
        {
            await WithClientAsync(AnonymousProvider(), async client =>
            {
                var resources = await client.ListResourcesAsync();
                resources.Select(r => r.Uri).Should().BeEquivalentTo(
                    "bifrost://schema/overview",
                    "bifrost://schema/customers",
                    "bifrost://schema/staff");

                var read = () => client.ReadResourceAsync("bifrost://schema/ledger_entries").AsTask();
                (await read.Should().ThrowAsync<McpException>())
                    .Which.Message.Should().Contain("Unknown table 'ledger_entries'");
            });
        }

        // ---- data tools return the caller's readable columns, never a denial or a denied value ----

        // detail=full and bifrost_row_context selected every model column, so a caller allowed to
        // read staff but not staff.ssn got access_denied for the whole call. They now select the
        // caller's readable projection: the allowed columns come back and ssn never does.
        [Fact]
        public async Task Anonymous_QueryDetailFull_ReturnsTheReadableColumns_WithoutTheDeniedOne()
        {
            await WithClientAsync(AnonymousProvider(), async client =>
            {
                var result = await CallAsync(client, "bifrost_query",
                    new Dictionary<string, object?> { ["table"] = "staff", ["detail"] = "full" });

                result.IsError.Should().NotBe(true, result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
                var rows = result.StructuredContent!.Value.GetProperty("rows").EnumerateArray().ToList();
                rows.Should().HaveCount(2);
                rows.Select(r => r.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray())
                    .Should().AllSatisfy(names => names.Should().Equal("id", "name"));
                result.StructuredContent!.Value.GetRawText().Should().NotContain("000-00-");
            });
        }

        [Fact]
        public async Task Admin_QueryDetailFull_StillReturnsEveryColumn()
        {
            await WithClientAsync(RoleProvider("admin"), async client =>
            {
                var result = await CallAsync(client, "bifrost_query",
                    new Dictionary<string, object?> { ["table"] = "staff", ["detail"] = "full" });

                result.IsError.Should().NotBe(true);
                result.StructuredContent!.Value.GetProperty("rows")[0].TryGetProperty("ssn", out _).Should().BeTrue();
            });
        }

        [Fact]
        public async Task Anonymous_RowContext_ReturnsTheReadableColumns_AndNoHiddenTable()
        {
            await WithClientAsync(AnonymousProvider(), async client =>
            {
                var staff = await CallAsync(client, "bifrost_row_context",
                    new Dictionary<string, object?> { ["table"] = "staff", ["id"] = 1 });
                staff.IsError.Should().NotBe(true, staff.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
                var row = staff.StructuredContent!.Value.GetProperty("row");
                row.EnumerateObject().Select(p => p.Name).OrderBy(n => n).Should().Equal("id", "name");
                staff.StructuredContent!.Value.GetRawText().Should().NotContain("000-00-");

                // customers is readable; its only child, ledger_entries, is not. The child summary
                // must be left out rather than fail the call or name the hidden table.
                var customer = await CallAsync(client, "bifrost_row_context",
                    new Dictionary<string, object?> { ["table"] = "customers", ["id"] = 1 });
                customer.IsError.Should().NotBe(true, customer.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
                customer.StructuredContent!.Value.GetProperty("row").GetProperty("name").GetString().Should().Be("Acme");
                customer.StructuredContent!.Value.GetRawText().Should().NotContain("ledger_entries");
            });
        }

        [Fact]
        public async Task Admin_RowContext_StillSummarisesTheChildTable()
        {
            await WithClientAsync(RoleProvider("admin"), async client =>
            {
                var customer = await CallAsync(client, "bifrost_row_context",
                    new Dictionary<string, object?> { ["table"] = "customers", ["id"] = 1 });
                customer.IsError.Should().NotBe(true, customer.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
                customer.StructuredContent!.Value.GetProperty("children").EnumerateArray()
                    .Select(c => c.GetProperty("table").GetString()).Should().Contain("ledger_entries");
            });
        }

        // The search compared every string column, denied ones included, so the read was refused and
        // the whole table dropped out of the results without a word: a caller who may read staff.name
        // found nobody by name. It searches the caller's readable columns.
        [Fact]
        public async Task Anonymous_Search_FindsRowsByReadableColumns_AndNeverByTheDeniedOne()
        {
            await WithClientAsync(AnonymousProvider(), async client =>
            {
                foreach (var args in new[]
                {
                    new Dictionary<string, object?> { ["term"] = "ann" },
                    new Dictionary<string, object?> { ["term"] = "ann", ["tables"] = new[] { "staff" } },
                })
                {
                    var found = await CallAsync(client, "bifrost_search", args);
                    found.IsError.Should().NotBe(true, found.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
                    var hit = found.StructuredContent!.Value.GetProperty("results").EnumerateArray().Should().ContainSingle().Subject;
                    hit.GetProperty("table").GetString().Should().Be("staff");
                    hit.GetProperty("displayName").GetString().Should().Be("Ann");
                    hit.GetProperty("matchedColumns").EnumerateArray().Select(c => c.GetString()).Should().Equal("name");
                }

                var byDenied = await CallAsync(client, "bifrost_search",
                    new Dictionary<string, object?> { ["term"] = "000-00" });
                byDenied.IsError.Should().NotBe(true);
                byDenied.StructuredContent!.Value.GetProperty("results").EnumerateArray().Should().BeEmpty(
                    "a match on a denied column would confirm its value");
            });
        }

        [Fact]
        public async Task Admin_Search_StillMatchesEveryStringColumn()
        {
            await WithClientAsync(RoleProvider("admin"), async client =>
            {
                var found = await CallAsync(client, "bifrost_search",
                    new Dictionary<string, object?> { ["term"] = "000-00-0002" });
                var hit = found.StructuredContent!.Value.GetProperty("results").EnumerateArray().Should().ContainSingle().Subject;
                hit.GetProperty("displayName").GetString().Should().Be("Ben");
                hit.GetProperty("matchedColumns").EnumerateArray().Select(c => c.GetString()).Should().Equal("ssn");
            });
        }

        // ---- admin caller: the filter is a policy check, not a blanket hide ----

        [Fact]
        public async Task Admin_SeesEveryTableAndColumn()
        {
            await WithClientAsync(RoleProvider("admin"), async client =>
            {
                var payload = (await CallAsync(client, "bifrost_schema_overview",
                    new Dictionary<string, object?> { ["detail"] = "full" })).StructuredContent!.Value;

                var tables = payload.GetProperty("tables").EnumerateArray()
                    .ToDictionary(t => t.GetProperty("name").GetString()!);
                tables.Keys.Should().BeEquivalentTo("customers", "ledger_entries", "staff");
                tables["staff"].GetProperty("columns").EnumerateArray().Select(c => c.GetString()!)
                    .Should().Contain(c => c.StartsWith("ssn:"));
                tables["customers"].GetProperty("referencedBy").EnumerateArray().Select(e => e.GetString()!)
                    .Should().Contain(e => e.Contains("ledger_entries"));
            });
        }

        // ---- helpers ---------------------------------------------------------

        private static async Task<CallToolResult> CallAsync(
            McpClient client, string tool, Dictionary<string, object?> args)
            => await client.CallToolAsync(tool, args);

        /// <summary>The default fail-closed posture: no principal, so an empty user context.</summary>
        private Func<CancellationToken, ValueTask<IDictionary<string, object?>>> AnonymousProvider()
            => McpTestIdentities.ProviderFor(_factory, _host.Services, principal: null);

        private Func<CancellationToken, ValueTask<IDictionary<string, object?>>> RoleProvider(params string[] roles)
            => McpTestIdentities.ProviderFor(_factory, _host.Services, McpTestIdentities.WithRoles(roles));

        private Task WithClientAsync(
            Func<CancellationToken, ValueTask<IDictionary<string, object?>>> provider, Func<McpClient, Task> body)
            => WithClientAsync(provider, enableWrites: false, body);

        private async Task WithClientAsync(
            Func<CancellationToken, ValueTask<IDictionary<string, object?>>> provider, bool enableWrites, Func<McpClient, Task> body)
        {
            var options = BifrostMcpServerFactory.CreateServerOptions(
                _executor, EndpointPath, userContextProviderAsync: provider,
                mutationExecutor: _host.Services.GetRequiredService<IMutationIntentExecutor>(),
                enableWrites: enableWrites);
            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            var transport = new StreamServerTransport(
                clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), serverName: "BifrostQL-introspection");
            await using var server = McpServer.Create(transport, options, loggerFactory: null, serviceProvider: null);
            using var stop = new CancellationTokenSource();
            var run = server.RunAsync(stop.Token);
            var client = await McpClient.CreateAsync(new StreamClientTransport(
                serverInput: clientToServer.Writer.AsStream(), serverOutput: serverToClient.Reader.AsStream()));
            try { await body(client); }
            finally
            {
                await client.DisposeAsync();
                await stop.CancelAsync();
                try { await run; } catch (OperationCanceledException) { }
            }
        }
    }
}
