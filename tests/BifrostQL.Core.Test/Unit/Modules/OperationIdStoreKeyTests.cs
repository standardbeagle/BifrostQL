using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.OperationId;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Modules;

/// <summary>Which stored key values are the one asked for, and which store collations are reported at load.</summary>
public sealed class OperationIdStoreKeyTests
{
    private const string Id = "7b0c1f0e-4d2a-4c9b-8f1e-1a2b3c4d5e6f";

    [Theory]
    [InlineData("nvarchar", "anna", "anna", true)]
    [InlineData("nvarchar", "anna", "Anna", false)]
    [InlineData("nvarchar", "jose", "jos\u00e9", false)]
    [InlineData("nvarchar", "anna", "anna ", false)]
    [InlineData("nvarchar", "anna ", "anna", false)]
    [InlineData("nchar", "anna    ", "anna", true)]
    [InlineData("nchar", "anna    ", "Anna", false)]
    [InlineData("nchar", "anna    ", "anna ", false)]
    [InlineData("int", 7, "7", true)]
    [InlineData("int", 7, "8", false)]
    [InlineData("nvarchar", null, "", false)]
    public void AKeyValue_IsTheSame_OnlyCharacterForCharacter(string type, object? stored, string asked, bool same)
        => OperationIdStore.IsSameKeyValue(SqlServerDialect.Instance, Store(type).GetTableFromDbName("operation_ids"), "caller", stored, asked).Should().Be(same);

    [Theory]
    [InlineData("char")]
    [InlineData("CHAR(20)")]
    public void OnSqlite_ACharColumnKeepsItsTrailingSpaces(string type)
        => OperationIdStore.IsSameKeyValue(SqliteDialect.Instance, Store(type).GetTableFromDbName("operation_ids"), "caller", "anna ", "anna").Should().BeFalse();

    [Fact]
    public void AKeyReadAsAGuid_IsTheSameInEitherCase()
    {
        var store = Store("char").GetTableFromDbName("operation_ids");

        OperationIdStore.IsSameKeyValue(SqlServerDialect.Instance, store, "operation_id", Guid.Parse(Id), Id.ToUpperInvariant()).Should().BeTrue();
        OperationIdStore.IsSameKeyValue(SqlServerDialect.Instance, store, "operation_id", Guid.Parse(Id), "other").Should().BeFalse();
    }

    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", true)]
    [InlineData("Latin1_General_100_CS_AI", true)]
    [InlineData("utf8mb4_0900_ai_ci", true)]
    [InlineData("utf8mb4_general_ci", true)]
    [InlineData("Latin1_General_100_BIN2", false)]
    [InlineData("utf8mb4_bin", false)]
    [InlineData(null, false)]
    public void AStoreThatIgnoresCaseOrAccents_IsReportedAtLoad(string? collation, bool reported)
    {
        var advisories = ModelConfigValidator.OperationIdStoreAdvisories(Store("nvarchar", collation));

        if (reported)
            advisories.Should().ContainSingle().Which.Should().Contain($"caller ({collation})").And.NotContain("table_name");
        else
            advisories.Should().BeEmpty();
    }

    private static IDbModel Store(string type, string? collation = null) => DbModelTestFixture.Create()
        .WithModelMetadata(MetadataKeys.OperationId.Store, "dbo.operation_ids")
        .WithTable("operation_ids", t => t
            .WithSchema("dbo")
            .WithColumn("tenant", type, collation: collation)
            .WithColumn("caller", type, collation: collation)
            .WithColumn("operation_id", type, collation: collation)
            .WithColumn("field_name", type, collation: collation)
            .WithColumn("table_name", "nvarchar", collation: collation))
        .Build();
}
