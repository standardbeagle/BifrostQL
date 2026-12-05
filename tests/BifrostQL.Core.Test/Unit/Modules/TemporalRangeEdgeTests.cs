using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Validation;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.MySql;
using BifrostQL.SqlServer;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Unit.Modules;

/// <summary>
/// Server validation refuses a date/time outside the column's storable window, read from the
/// dialect's type mapper. The windows ended a day or a fraction early, so values the engine
/// stores were refused: SQL Server smalldatetime's last day (2079-06-06 after midnight), MySQL
/// DATETIME(6)'s last microsecond, and MySQL TIMESTAMP's first and last UTC days. Each
/// boundary is pinned on both sides with the production mappers. Found by the TypeMuseum scenario.
/// </summary>
public sealed class TemporalRangeEdgeTests
{
    [Theory]
    [InlineData("2079-06-06T23:59:00")]
    [InlineData("2079-06-06T23:59:29.998")]
    [InlineData("1900-01-01T00:00:00")]
    public async Task SqlServerSmallDateTime_AcceptsItsWholeLastDay(string value)
        => (await ValidateAsync(SqlServerTypeMapper.Instance, "smalldatetime", value)).Should().BeEmpty();

    [Theory]
    [InlineData("2079-06-07T00:00:00")]
    [InlineData("1899-12-31T23:59:00")]
    public async Task SqlServerSmallDateTime_StillRefusesOutsideIt(string value)
        => (await ValidateAsync(SqlServerTypeMapper.Instance, "smalldatetime", value)).Should().ContainSingle(e => e.Contains("must be between"));

    [Theory]
    [InlineData("datetime", "9999-12-31T23:59:59.999999")]
    [InlineData("datetime", "1000-01-01T00:00:00")]
    [InlineData("timestamp", "1970-01-01T00:00:01")]
    [InlineData("timestamp", "2038-01-19T03:14:07.999999")]
    public async Task MySqlDateTimeAndTimestamp_AcceptTheirStorableEdges(string type, string value)
        => (await ValidateAsync(MySqlTypeMapper.Instance, type, value)).Should().BeEmpty();

    [Theory]
    [InlineData("datetime", "0999-12-31T23:59:59")]
    [InlineData("timestamp", "1969-12-31T00:00:00")]
    [InlineData("timestamp", "2038-01-20T00:00:00")]
    public async Task MySqlDateTimeAndTimestamp_StillRefuseWhatNoZoneStores(string type, string value)
        => (await ValidateAsync(MySqlTypeMapper.Instance, type, value)).Should().ContainSingle(e => e.Contains("must be between"));

    private static async Task<IReadOnlyList<string>> ValidateAsync(ITypeMapper mapper, string dataType, string value)
    {
        var model = DbModelTestFixture.Create()
            .WithTypeMapper(mapper)
            .WithTable("Visits", t => t.WithPrimaryKey("Id").WithColumn("At", dataType, isNullable: true))
            .Build();
        var result = await new ExtendedServerValidationTransformer().TransformAsync(
            model.GetTableFromDbName("Visits"), MutationType.Insert,
            new Dictionary<string, object?> { ["At"] = value },
            new MutationTransformContext { Model = model, UserContext = new Dictionary<string, object?>() });
        return result.Errors.ToList();
    }
}
