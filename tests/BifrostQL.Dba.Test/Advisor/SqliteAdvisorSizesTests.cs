using BifrostQL.Core.Model;
using BifrostQL.Dba.Advisor;
using BifrostQL.Dba.Session;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.Advisor;

/// <summary>
/// The SQLite advisor's sizes come from the database file's b-trees: the bundled SQLite (the one
/// bifrostui ships and these tests load) has no <c>dbstat</c>, so a dbstat-only catalog left every
/// size empty and the space trade-off fell back to row-count guesses.
/// </summary>
public sealed class SqliteAdvisorSizesTests
{
    [Fact]
    public async Task Table_and_index_sizes_are_read_from_a_real_file_without_dbstat()
    {
        await using var db = await DbaTestDb.CreateAsync(BifrostDbProvider.Sqlite, "dba-advisor-sizes");
        var session = await db.SessionAsync();
        session.Capabilities.Has(DbaCapabilityFlags.DbStat).Should().BeFalse("the bundled SQLite has no dbstat: the case this pins");
        var pageSize = Convert.ToInt64(await db.ScalarAsync("PRAGMA page_size"), System.Globalization.CultureInfo.InvariantCulture);

        await using var conn = await session.OpenAsync(CancellationToken.None);
        var tables = await new SqliteAdvisorCatalog().TablesAsync(session, conn, null, CancellationToken.None);

        var orders = tables.Single(t => t.Name == "orders");
        orders.TableBytes.Should().BeGreaterThan(pageSize, "~20k rows take more than one page");
        (orders.TableBytes!.Value % pageSize).Should().Be(0, "sizes are whole pages");

        var secondary = orders.Indexes.Where(i => i.Name.StartsWith("ix_", StringComparison.Ordinal)).ToList();
        secondary.Select(i => i.Name).Should().Contain(["ix_orders_customer", "ix_orders_customer_dup", "ix_orders_customer_status"]);
        secondary.Should().AllSatisfy(i =>
        {
            i.SizeBytes.Should().BeGreaterThan(pageSize, $"{i.Name} has a measured size over one page");
            (i.SizeBytes!.Value % pageSize).Should().Be(0);
        });
        secondary.Single(i => i.Name == "ix_orders_customer").SizeBytes
            .Should().Be(secondary.Single(i => i.Name == "ix_orders_customer_dup").SizeBytes, "two identical indexes are the same size");
        secondary.Should().AllSatisfy(i => i.SizeBytes.Should().BeLessThan(orders.TableBytes!.Value, "a narrow index is smaller than its table"));
    }
}
