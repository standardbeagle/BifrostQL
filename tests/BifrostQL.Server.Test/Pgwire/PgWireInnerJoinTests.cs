using System.Security.Claims;
using BifrostQL.Core.Model;
using BifrostQL.Server.Auth;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Pgwire
{
    /// <summary>
    /// An INNER JOIN over pgwire drops a row whose joined row is missing or hidden from the caller by
    /// the joined table's row filter. Such rows used to come back with NULLs in the joined columns,
    /// as an outer join gives. The rows are dropped in the query, so LIMIT, OFFSET and the
    /// max-query-rows ceiling all count joined rows.
    /// </summary>
    public sealed class PgWireInnerJoinTests : IAsyncLifetime
    {
        private const int Ceiling = 6;
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

        private static readonly string[] MetadataRules =
        {
            $":root {{ {MetadataKeys.Model.MaxQueryRows}: {Ceiling} }}",
            "*.orders { tenant-filter: tenant_id }",
            "*.customers { tenant-filter: tenant_id }",
        };

        // Items 3, 6 and 7 belong to tenant-b's orders, item 8 to no order: tenant-a joins 1, 2, 4, 5.
        // Order 4 is tenant-a's own, but its customer is tenant-b's.
        private static readonly string[] SeedSql =
        {
            "DROP TABLE IF EXISTS order_items",
            "DROP TABLE IF EXISTS orders",
            "DROP TABLE IF EXISTS customers",
            "CREATE TABLE customers (id INTEGER PRIMARY KEY, tenant_id TEXT NOT NULL, name TEXT NOT NULL)",
            "CREATE TABLE orders (id INTEGER PRIMARY KEY, tenant_id TEXT NOT NULL, customer_id INTEGER NOT NULL REFERENCES customers(id), total INTEGER NOT NULL)",
            "CREATE TABLE order_items (id INTEGER PRIMARY KEY, order_id INTEGER REFERENCES orders(id), qty INTEGER NOT NULL)",
            "INSERT INTO customers(id, tenant_id, name) VALUES (1, 'tenant-a', 'ada'), (2, 'tenant-b', 'bea')",
            "INSERT INTO orders(id, tenant_id, customer_id, total) VALUES (1, 'tenant-a', 1, 10), (2, 'tenant-b', 2, 20), (3, 'tenant-a', 1, 30), (4, 'tenant-a', 2, 40)",
            """
            INSERT INTO order_items(id, order_id, qty) VALUES
                (1, 1, 5), (2, 1, 6), (3, 2, 5), (4, 3, 5), (5, 3, 6), (6, 2, 6), (7, 2, 7), (8, NULL, 5)
            """,
        };

        private PgWireRealDbHarness _harness = null!;

        public async ValueTask InitializeAsync()
            => _harness = await PgWireRealDbHarness.StartAsync(nameof(PgWireInnerJoinTests), MetadataRules, SeedSql);

        public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

        [Fact]
        public async Task ARowWhoseJoinedRowTheCallerCannotSee_OrThatHasNone_IsDropped()
        {
            var result = await QueryAsync(
                "SELECT i.id, o.id, o.total FROM order_items i INNER JOIN orders o ON i.order_id = o.id ORDER BY i.id LIMIT 6");

            result.Rows.Select(r => string.Join("|", r)).Should().Equal("1|1|10", "2|1|10", "4|3|30", "5|3|30");
            result.CommandTag.Should().Be("SELECT 4");
        }

        [Fact]
        public async Task TheOtherTenant_JoinsItsOwnRows()
        {
            var result = await _harness.QueryAsync(Tenant("tenant-b"),
                "SELECT i.id, o.total FROM order_items i INNER JOIN orders o ON i.order_id = o.id ORDER BY i.id LIMIT 6");

            result.HasError.Should().BeFalse(result.ErrorMessage);
            result.Rows.Select(r => string.Join("|", r)).Should().Equal("3|20", "6|20", "7|20");
        }

        [Fact]
        public async Task TheJoinDropsRows_WhenNoJoinedColumnIsSelected()
        {
            var result = await QueryAsync(
                "SELECT i.id FROM order_items i JOIN orders o ON o.id = i.order_id ORDER BY i.id LIMIT 6");

            result.Rows.Select(r => r[0]).Should().Equal("1", "2", "4", "5");
        }

        [Fact]
        public async Task SelectStar_DropsTheSameRows()
        {
            var result = await QueryAsync(
                "SELECT * FROM order_items i JOIN orders o ON o.id = i.order_id ORDER BY i.id LIMIT 6");

            result.Rows.Select(r => r[0]).Should().Equal("1", "2", "4", "5");
            result.Rows.SelectMany(r => r).Should().NotContainNulls();
        }

        [Theory]
        [InlineData("LIMIT 3", "1,2,4")]
        [InlineData("LIMIT 3 OFFSET 2", "4,5")]
        [InlineData("LIMIT 1 OFFSET 2", "4")]
        public async Task LimitAndOffset_CountJoinedRows(string window, string expected)
        {
            var result = await QueryAsync(
                $"SELECT i.id, o.total FROM order_items i INNER JOIN orders o ON i.order_id = o.id ORDER BY i.id {window}");

            string.Join(",", result.Rows.Select(r => r[0])).Should().Be(expected);
        }

        [Fact]
        public async Task TheRowCeiling_CountsJoinedRows()
        {
            // Control: the eight items alone are over the ceiling.
            var alone = await _harness.QueryAsync(Tenant("tenant-a"), "SELECT id FROM order_items");
            alone.ErrorSqlState.Should().Be("54000");

            var joined = await QueryAsync("SELECT i.id, o.total FROM order_items i JOIN orders o ON i.order_id = o.id");

            joined.Rows.Should().HaveCount(4, "the four joined rows fit under the ceiling");
        }

        [Fact]
        public async Task AnOrInWhere_DoesNotBringDroppedRowsBack()
        {
            var result = await QueryAsync(
                "SELECT i.id, o.total FROM order_items i JOIN orders o ON i.order_id = o.id WHERE i.qty = 5 OR i.id > 5 ORDER BY i.id LIMIT 6");

            result.Rows.Select(r => string.Join("|", r)).Should().Equal("1|10", "4|30");
        }

        [Fact]
        public async Task RowFilters_HoldOnBothTables()
        {
            // Order 2 is hidden by the FROM table's filter, order 4 because its customer is hidden.
            var result = await QueryAsync(
                "SELECT o.id, c.name FROM orders o JOIN customers c ON o.customer_id = c.id ORDER BY o.id DESC LIMIT 6");

            result.Rows.Select(r => string.Join("|", r)).Should().Equal("3|ada", "1|ada");
        }

        [Fact]
        public async Task TheExtendedProtocol_DropsTheSameRows()
        {
            await using var frontDoor = _harness.OpenFrontDoor(); // signs in as tenant-a
            var client = (await frontDoor.OpenSessionAsync()).Client;

            await client.SendParseAsync("",
                "SELECT i.id, o.total FROM order_items i JOIN orders o ON i.order_id = o.id WHERE i.qty = $1 ORDER BY i.id");
            await client.SendBindAsync("", "", "5");
            await client.SendExecuteAsync("");
            await client.SendSyncAsync();
            var result = await client.ReadExtendedUntilReadyAsync().WaitAsync(Timeout);

            result.HasError.Should().BeFalse();
            result.Rows.Select(r => string.Join("|", r)).Should().Equal("1|10", "4|30");
        }

        private async Task<SimpleQueryResult> QueryAsync(string sql)
        {
            var result = await _harness.QueryAsync(Tenant("tenant-a"), sql);
            result.HasError.Should().BeFalse(result.ErrorMessage);
            return result;
        }

        private static ClaimsPrincipal Tenant(string tenantId) =>
            new(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "user-1"),
                new Claim(LocalAuthClaims.Tenant, tenantId),
            }, authenticationType: "pgwire"));
    }
}
