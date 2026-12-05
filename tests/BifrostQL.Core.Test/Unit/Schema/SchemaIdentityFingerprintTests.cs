using BifrostQL.Core.Model;
using BifrostQL.Core.Schema;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Schema;

/// <summary>
/// <see cref="SchemaIdentity.Of"/> is the fingerprint a schema reload reports (<c>schemaHash</c>,
/// <c>changed</c>) so a deployment can check every instance picked up a change. A reload re-reads
/// metadata from <c>IMetadataSource</c> sources, so a change to table or column metadata (a policy,
/// a tenant filter) is a change of the served model and must change the fingerprint; identical
/// models must keep it.
/// </summary>
public sealed class SchemaIdentityFingerprintTests
{
    private static DbModel Model(
        IDictionary<string, object?>? tableMetadata = null, IDictionary<string, object?>? columnMetadata = null)
    {
        var columns = new[]
        {
            new ColumnDto
            {
                ColumnName = "id", GraphQlName = "id", DataType = "int", IsPrimaryKey = true, OrdinalPosition = 1,
            },
            new ColumnDto
            {
                ColumnName = "body", GraphQlName = "body", DataType = "text", OrdinalPosition = 2,
                Metadata = columnMetadata ?? new Dictionary<string, object?>(),
            },
        };
        var table = new DbTable
        {
            TableSchema = "main", DbName = "documents", GraphQlName = "documents",
            NormalizedName = "documents", TableType = "BASE TABLE",
            ColumnLookup = columns.ToDictionary(c => c.DbName),
            GraphQlLookup = columns.ToDictionary(c => c.GraphQlName),
            Metadata = tableMetadata ?? new Dictionary<string, object?>(),
        };
        return new DbModel { Tables = new[] { table } };
    }

    [Fact]
    public void Identical_models_have_the_same_fingerprint()
    {
        SchemaIdentity.Of(Model(new Dictionary<string, object?> { ["policy-read-deny"] = "body" }))
            .Should().Be(SchemaIdentity.Of(Model(new Dictionary<string, object?> { ["policy-read-deny"] = "body" })));
    }

    [Fact]
    public void A_table_metadata_change_changes_the_fingerprint()
    {
        SchemaIdentity.Of(Model(new Dictionary<string, object?> { ["policy-read-deny"] = "body" }))
            .Should().NotBe(SchemaIdentity.Of(Model()));
        SchemaIdentity.Of(Model(new Dictionary<string, object?> { ["tenant-filter"] = "tenant_a" }))
            .Should().NotBe(SchemaIdentity.Of(Model(new Dictionary<string, object?> { ["tenant-filter"] = "tenant_b" })));
    }

    [Fact]
    public void A_column_metadata_change_changes_the_fingerprint()
    {
        SchemaIdentity.Of(Model(columnMetadata: new Dictionary<string, object?> { ["format"] = "email" }))
            .Should().NotBe(SchemaIdentity.Of(Model()));
    }
}
