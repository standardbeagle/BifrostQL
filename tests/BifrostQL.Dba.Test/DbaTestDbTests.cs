using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test;

/// <summary>
/// The standard fixture every slice builds on seeds on each engine, and a session against it
/// probes and answers the capabilities kind. Server engines run where their
/// BIFROST_TEST_* variable is set (docker-compose.test.yml locally, CI service containers).
/// </summary>
public sealed class DbaTestDbTests
{
    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task The_standard_fixture_seeds_and_probes(BifrostDbProvider engine)
    {
        Skip.IfNot(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? null : DbaTestDb.NotConfiguredReason(engine));
        await using var db = await DbaTestDb.CreateAsync(engine, "dba-fixture");

        Convert.ToInt64(await db.ScalarAsync("SELECT COUNT(*) FROM orders"), CultureInfo.InvariantCulture).Should().Be(DbaTestDb.OrderRows);
        Convert.ToInt64(await db.ScalarAsync("SELECT COUNT(*) FROM order_lines"), CultureInfo.InvariantCulture).Should().Be(DbaTestDb.OrderRows);
        Convert.ToInt64(await db.ScalarAsync("SELECT COUNT(*) FROM customers"), CultureInfo.InvariantCulture).Should().Be(DbaTestDb.CustomerRows);
        if (engine != BifrostDbProvider.Sqlite)
            Convert.ToInt64(await db.ScalarAsync("SELECT COUNT(*) FROM events"), CultureInfo.InvariantCulture).Should().Be(3000);

        var session = await db.SessionAsync();
        session.Engine.Should().Be(engine);
        session.Capabilities.Version.Should().NotBeNullOrWhiteSpace();
        session.Capabilities.CanWriteDdl.Should().NotBe(DbaWriteAbility.No, "the fixture's login owns its database");
    }
}
