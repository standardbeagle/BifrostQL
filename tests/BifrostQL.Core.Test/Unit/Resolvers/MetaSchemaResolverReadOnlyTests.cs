using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using FluentAssertions;

namespace BifrostQL.Core.Test.Unit.Resolvers;

/// <summary>
/// Pins <c>_dbSchema.columns.isReadOnly</c>: a column the caller can never write a value
/// to (identity, computed, auto-populated). A primary key is not one of them: an insert
/// into a natural-key table (<c>Course(Code, Year, Section)</c>, <c>SalesOrder(OrderId)</c>
/// with no identity) must carry its key, and <c>Insert_&lt;t&gt;</c> requires it. Reported
/// as read-only, every key column was dropped from the editor's Add form, so such a table
/// could not take a row at all (H-27). A key is told apart by <c>isPrimaryKey</c>.
/// </summary>
public sealed class MetaSchemaResolverReadOnlyTests
{
    private static Dictionary<string, (bool ReadOnly, bool Key)> ResolveColumns(IDbModel model, string tableName)
    {
        var resolver = new MetaSchemaResolver(model);
        var result = resolver.ResolveAsync(new NullArgContext()).AsTask().GetAwaiter().GetResult();
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray()
            .First(t => t.GetProperty("graphQlName").GetString() == tableName)
            .GetProperty("columns").EnumerateArray()
            .ToDictionary(
                c => c.GetProperty("graphQlName").GetString()!,
                c => (c.GetProperty("isReadOnly").GetBoolean(), c.GetProperty("isPrimaryKey").GetBoolean()));
    }

    [Fact]
    public void NaturalKeyColumns_AreKeysButNotReadOnly()
    {
        var model = DbModelTestFixture.Create()
            .WithTable("Enrollment", t => t
                .WithColumn("CourseCode", "nvarchar", isPrimaryKey: true)
                .WithColumn("Year", "int", isPrimaryKey: true)
                .WithColumn("Grade", "nvarchar", isNullable: true))
            .Build();

        var columns = ResolveColumns(model, "Enrollment");

        columns["CourseCode"].Should().Be((false, true), "a natural key is written on insert");
        columns["Year"].Should().Be((false, true), "every column of a composite key is written on insert");
        columns["Grade"].Should().Be((false, false));
    }

    [Fact]
    public void IdentityAndComputedColumns_StayReadOnly()
    {
        var model = DbModelTestFixture.Create()
            .WithTable("Orders", t => t
                .WithColumn("Id", "int", isPrimaryKey: true, isIdentity: true)
                .WithColumn("Total", "decimal", isComputed: true)
                .WithColumn("Note", "nvarchar", isNullable: true))
            .Build();

        var columns = ResolveColumns(model, "Orders");

        columns["Id"].Should().Be((true, true), "the database generates an identity key");
        columns["Total"].ReadOnly.Should().BeTrue("a computed column takes no value");
        columns["Note"].ReadOnly.Should().BeFalse();
    }

    private sealed class NullArgContext : IBifrostFieldContext
    {
        public string FieldName => "_dbSchema";
        public string? FieldAlias => null;
        public object? Source => null;
        public IReadOnlyList<object> Path => Array.Empty<object>();
        public IDictionary<string, object?> UserContext => new Dictionary<string, object?>();
        public IServiceProvider? RequestServices => null;
        public bool HasSubFields => true;
        public object Document => null!;
        public object Operation => null!;
        public object Variables => null!;
        public IDictionary<string, object?> InputExtensions => new Dictionary<string, object?>();
        public CancellationToken CancellationToken => CancellationToken.None;
        public bool HasArgument(string name) => false;
        public T? GetArgument<T>(string name) => default;
    }
}
