using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Model;
using FluentAssertions;
using Xunit;
using NSubstitute;

namespace BifrostQL.Core.Test.Unit.Modules;

public sealed class RowCapabilityProviderTests
{
    [Fact]
    public void Collector_EmitsCanOnlyForRowScopedTable()
    {
        var table = TestTable("policy-row-scope: user_id = {user_id}; policy-actions: update, delete");

        var definition = ComputedColumnConfigCollector.FromTable(table)
            .Single(c => c.Name == RowCapabilityProvider.FieldName);

        definition.GraphQlType.Should().Be("RowCapabilities!");
        definition.Dependencies.Should().Equal("user_id");
        definition.ExpressionOrProvider.Should().Be(RowCapabilityProvider.ProviderName);
        ComputedColumnConfigCollector.FromTable(TestTable("policy-actions: update"))
            .Should().NotContain(c => c.Name == RowCapabilityProvider.FieldName);
    }

    [Fact]
    public async Task Provider_ComposesScopeAndActionAndFailsClosedWithoutUser()
    {
        var table = TestTable("policy-row-scope: user_id = {user_id}; policy-actions: update, delete; policy-row-scope-exempt: time.edit_others");
        var provider = new RowCapabilityProvider();

        var own = await Compute(provider, table, Row(user: 1), Caller(userId: 1));
        var colleague = await Compute(provider, table, Row(user: 2), Caller(userId: 1));
        var exempt = await Compute(provider, table, Row(user: 2), Caller(userId: 1, grants: "time.edit_others"));
        var missing = await Compute(provider, table, Row(user: 2), Caller(userId: null));

        own.Update.Should().BeTrue();
        colleague.Update.Should().BeFalse();
        exempt.Update.Should().BeTrue();
        missing.Update.Should().BeFalse();
    }

    [Theory]
    [InlineData(TableWriteGrants.Update, true, false)]
    [InlineData(TableWriteGrants.Delete, false, true)]
    [InlineData(TableWriteGrants.None, false, false)]
    [InlineData(TableWriteGrants.All, true, true)]
    public async Task Provider_NarrowsTheRowAnswerByTheDatabaseLoginsGrants(TableWriteGrants grants, bool update, bool delete)
    {
        // G-05: _can answered update/delete true on the caller's own row for a database
        // login that held no such grant, while _dbSchema.allowedActions now says otherwise.
        var table = TestTable("policy-row-scope: user_id = {user_id}; policy-actions: update, delete");
        table.LoginGrants.Returns(grants);

        var own = await Compute(new RowCapabilityProvider(), table, Row(user: 1), Caller(userId: 1));

        own.Update.Should().Be(update);
        own.Delete.Should().Be(delete);
    }

    [Fact]
    public void Collector_DependsOnTheScopeColumnNamedByTheExpression()
    {
        var table = TestTable("policy-row-scope: household_id = {household_id}; policy-actions: update, delete");

        ComputedColumnConfigCollector.FromTable(table)
            .Single(c => c.Name == RowCapabilityProvider.FieldName)
            .Dependencies.Should().Equal("household_id");
    }

    [Fact]
    public async Task Provider_ResolvesTheContextKeyNamedByTheExpression_NotTheUserId()
    {
        // household_id = {household_id}: the row's household is compared with the
        // caller's household_id context value, never with the caller's user id. The
        // context value arrives as an int while the row value is the reader's long,
        // so the comparison must coerce like the transformers do, not ToString.
        var table = TestTable("policy-row-scope: household_id = {household_id}; policy-actions: update, delete");
        var provider = new RowCapabilityProvider();

        var own = await Compute(provider, table, Row(user: 42, household: 7L), Caller(userId: 42, householdId: 7));
        var other = await Compute(provider, table, Row(user: 42, household: 8L), Caller(userId: 42, householdId: 7));
        var missing = await Compute(provider, table, Row(user: 42, household: 7L), Caller(userId: 42));

        own.Update.Should().BeTrue();
        own.Delete.Should().BeTrue();
        other.Update.Should().BeFalse();
        missing.Update.Should().BeFalse("a missing context value fails closed like RowScopeCompiler.Compile");
    }

    [Fact]
    public async Task Provider_ReadsTheScopeColumnByGraphQlNameWhenTheRowIsKeyedThatWay()
    {
        var table = TestTable("policy-row-scope: user_id = {user_id}; policy-actions: update");
        var provider = new RowCapabilityProvider();

        var own = await Compute(provider, table, new Dictionary<string, object?> { ["userId"] = 1L }, Caller(userId: 1));

        own.Update.Should().BeTrue();
    }

    [Fact]
    public void Collector_EmitsCanForSelfDenyTable_DependingOnTheSelfColumn()
    {
        var selfDenyOnly = ComputedColumnConfigCollector.FromTable(
                TestTable("policy-actions: update; policy-self-deny: profile_id; policy-self-column: user_id"))
            .Single(c => c.Name == RowCapabilityProvider.FieldName);
        selfDenyOnly.Dependencies.Should().Equal("user_id");

        var both = ComputedColumnConfigCollector.FromTable(
                TestTable("policy-row-scope: household_id = {household_id}; policy-actions: update; policy-self-deny: profile_id; policy-self-column: user_id"))
            .Single(c => c.Name == RowCapabilityProvider.FieldName);
        both.Dependencies.Should().BeEquivalentTo("household_id", "user_id");
    }

    [Fact]
    public async Task Provider_SelfDenyRefusesUpdateOnTheCallersOwnRow_AdminIncluded()
    {
        // policy-self-column defaults to user_id when omitted (PolicyConfigCollector). The list
        // names every column the caller could write besides the self column, so no update of the
        // caller's own row can succeed.
        var table = TestTable("policy-actions: update, delete; policy-self-deny: profile_id, household_id; policy-admin-role: admin");
        var provider = new RowCapabilityProvider();

        // The read projects SelfDeny.RenderNotOwnRow as 1/0 (no projection when the caller has
        // no user id); the provider reads it rather than comparing in C#.
        var own = await Compute(provider, table, NotOwnRow(Row(user: 1, profile: 5), 0), Caller(userId: 1));
        var colleague = await Compute(provider, table, NotOwnRow(Row(user: 2, profile: 5), 1), Caller(userId: 1));
        var adminOwn = await Compute(provider, table, NotOwnRow(Row(user: 1, profile: 5), 0), Admin(userId: 1));
        var missing = await Compute(provider, table, Row(user: 2, profile: 5), Caller(userId: null));

        own.Update.Should().BeFalse("self-deny excludes the caller's own row from update");
        own.Delete.Should().BeTrue("self-deny narrows update only");
        colleague.Update.Should().BeTrue();
        adminOwn.Update.Should().BeFalse("the admin bypass is deliberately not consulted for self-deny");
        missing.Update.Should().BeFalse("a missing user id fails closed like PolicyMutationTransformer");
    }

    [Fact]
    public async Task Provider_SelfDenyLeavesUpdateOnTheCallersOwnRow_WhenAnotherColumnIsWritable()
    {
        // The write refuses only an update that writes profile_id or the self column on the
        // caller's own row; an update of household_id succeeds, so _can.update says so.
        var table = TestTable("policy-actions: update, delete; policy-self-deny: profile_id; policy-admin-role: admin");
        var provider = new RowCapabilityProvider();

        var own = await Compute(provider, table, NotOwnRow(Row(user: 1, profile: 5), 0), Caller(userId: 1));
        var adminOwn = await Compute(provider, table, NotOwnRow(Row(user: 1, profile: 5), 0), Admin(userId: 1));
        var missing = await Compute(provider, table, Row(user: 2, profile: 5), Caller(userId: null));

        own.Update.Should().BeTrue("household_id is writable and not listed");
        adminOwn.Update.Should().BeTrue();
        missing.Update.Should().BeFalse("a row with no projected owner answer still fails closed");
    }

    [Fact]
    public async Task Provider_SelfDenyCountsOnlyTheColumnsThisCallerMayWrite()
    {
        // household_id is write-denied for everyone, so profile_id (listed) and user_id (the
        // self column) are all an update could set: the caller's own row has no update.
        var denied = TestTable("policy-actions: update; policy-self-deny: profile_id; policy-write-deny: household_id");
        // household_id is denied only to contractors: anyone else can still update their own row.
        var roleDenied = TestTable("policy-actions: update; policy-self-deny: profile_id; policy-write-deny: household_id; policy-write-deny-roles: contractor");
        var provider = new RowCapabilityProvider();
        var ownRow = NotOwnRow(Row(user: 1, profile: 5), 0);

        (await Compute(provider, denied, ownRow, Caller(userId: 1))).Update.Should().BeFalse();
        (await Compute(provider, roleDenied, ownRow, Caller(userId: 1, null, "contractor"))).Update.Should().BeFalse("nothing unlisted is writable for a contractor");
        (await Compute(provider, roleDenied, ownRow, Caller(userId: 1))).Update.Should().BeTrue();
        (await Compute(provider, denied, NotOwnRow(Row(user: 2, profile: 5), 1), Caller(userId: 1))).Update.Should().BeTrue("another person's row");
    }

    [Fact]
    public async Task Provider_SelfDenyCountsNeitherAnIdentityColumnNorAListedKey()
    {
        var provider = new RowCapabilityProvider();
        var ownRow = NotOwnRow(Row(user: 1, profile: 5), 0);

        // seq is an identity column no engine updates: profile_id (listed) is all an update could set.
        var identity = KeyedTable("policy-actions: update; policy-self-deny: profile_id",
            new ColumnDto { ColumnName = "seq", GraphQlName = "seq", DataType = "int", IsIdentity = true });
        (await Compute(provider, identity, ownRow, Caller(userId: 1))).Update.Should().BeFalse();

        // The key is listed: every update sends it, so none of the caller's own row can land.
        var keyListed = KeyedTable("policy-actions: update; policy-self-deny: id",
            new ColumnDto { ColumnName = "note", GraphQlName = "note", DataType = "nvarchar" });
        (await Compute(provider, keyListed, ownRow, Caller(userId: 1))).Update.Should().BeFalse();
        (await Compute(provider, keyListed, NotOwnRow(Row(user: 2, profile: 5), 1), Caller(userId: 1))).Update.Should().BeTrue();
    }

    /// <summary>A table keyed by <c>id</c> with <c>user_id</c>, <c>profile_id</c> and <paramref name="extra"/>.</summary>
    private static IDbTable KeyedTable(string metadata, ColumnDto extra)
    {
        var table = TestTable(metadata);
        var id = new ColumnDto { ColumnName = "id", GraphQlName = "id", DataType = "int", IsPrimaryKey = true };
        var columns = new[]
        {
            id,
            new ColumnDto { ColumnName = "user_id", GraphQlName = "userId", DataType = "int" },
            new ColumnDto { ColumnName = "profile_id", GraphQlName = "profileId", DataType = "int" },
            extra,
        };
        table.Columns.Returns(columns);
        table.KeyColumns.Returns(new[] { id });
        table.ColumnLookup.Returns(columns.ToDictionary(c => c.ColumnName, StringComparer.OrdinalIgnoreCase));
        table.GraphQlLookup.Returns(columns.ToDictionary(c => c.GraphQlName, StringComparer.OrdinalIgnoreCase));
        return table;
    }

    [Fact]
    public async Task Provider_SelfDenyComposesWithRowScope()
    {
        var table = TestTable("policy-row-scope: user_id = {user_id}; policy-actions: update, delete; policy-self-deny: profile_id, household_id");
        var provider = new RowCapabilityProvider();

        var own = await Compute(provider, table, NotOwnRow(Row(user: 1, profile: 5), 0), Caller(userId: 1));
        var colleague = await Compute(provider, table, NotOwnRow(Row(user: 2, profile: 5), 1), Caller(userId: 1));

        own.Should().Be(new RowCapabilities(Update: false, Delete: true));
        colleague.Should().Be(new RowCapabilities(Update: false, Delete: false));
    }

    [Fact]
    public async Task Provider_DeleteFollowsTheActionList()
    {
        var provider = new RowCapabilityProvider();

        var listed = await Compute(provider, TestTable("policy-row-scope: user_id = {user_id}; policy-actions: update, delete"), Row(user: 1), Caller(userId: 1));
        var unlisted = await Compute(provider, TestTable("policy-row-scope: user_id = {user_id}; policy-actions: update"), Row(user: 1), Caller(userId: 1));

        listed.Delete.Should().BeTrue();
        unlisted.Delete.Should().BeFalse("an unlisted action is refused even on the caller's own row");
        unlisted.Update.Should().BeTrue();
    }

    [Fact]
    public async Task Provider_ActionGateComposesWithScope_UpdateUnlistedIsFalseOnOwnRow()
    {
        var table = TestTable("policy-row-scope: user_id = {user_id}; policy-actions: delete");

        var own = await Compute(new RowCapabilityProvider(), table, Row(user: 1), Caller(userId: 1));

        own.Should().Be(new RowCapabilities(Update: false, Delete: true));
    }

    [Fact]
    public async Task Provider_AdminIsCapableOnEveryRow()
    {
        var table = TestTable("policy-row-scope: user_id = {user_id}; policy-actions: update, delete; policy-admin-role: admin");
        var provider = new RowCapabilityProvider();

        var own = await Compute(provider, table, Row(user: 1), Admin(userId: 1));
        var other = await Compute(provider, table, Row(user: 2), Admin(userId: 1));

        own.Should().Be(new RowCapabilities(Update: true, Delete: true));
        other.Should().Be(new RowCapabilities(Update: true, Delete: true));
    }

    [Fact]
    public void Collector_EmitsCanForAWriteScopedTable_WithNoOtherPolicy()
    {
        ComputedColumnConfigCollector.FromTable(TestTable("policy-write-scope: user_id = {user_id}"))
            .Should().ContainSingle(c => c.Name == RowCapabilityProvider.FieldName);
    }

    [Fact]
    public async Task Provider_WriteScope_ReadsTheProjectedPredicate_AndFailsClosedWithoutIt()
    {
        var table = TestTable("policy-write-scope: user_id = {user_id}; policy-write-scope-exempt: time.edit_others");
        var provider = new RowCapabilityProvider();
        IReadOnlyDictionary<string, object?> Projected(object? value)
            => new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["user_id"] = 2L, [RowCapabilityProvider.WriteScopeColumn] = value,
            };

        (await Compute(provider, table, Projected(1), Caller(userId: 1))).Should().Be(new RowCapabilities(true, true));
        (await Compute(provider, table, Projected(0), Caller(userId: 1))).Should().Be(new RowCapabilities(false, false));
        (await Compute(provider, table, Projected(null), Caller(userId: 1))).Should().Be(new RowCapabilities(false, false));
        (await Compute(provider, table, Row(user: 1), Caller(userId: 1)))
            .Should().Be(new RowCapabilities(false, false), "no projection: the row is never judged in C#, so it is not capable");
        // Exempt: the scope does not bind, so no projection is needed.
        (await Compute(provider, table, Row(user: 2), Caller(userId: 1, grants: "time.edit_others")))
            .Should().Be(new RowCapabilities(true, true));
    }

    [Fact]
    public void Collector_EmitsNothingForATableWithoutPolicy()
    {
        ComputedColumnConfigCollector.FromTable(TestTable(""))
            .Should().NotContain(c => c.Name == RowCapabilityProvider.FieldName);
    }

    private static async Task<RowCapabilities> Compute(
        RowCapabilityProvider provider,
        IDbTable table,
        IReadOnlyDictionary<string, object?> row,
        IDictionary<string, object?> userContext)
    {
        var definition = ComputedColumnConfigCollector.FromTable(table).Single(c => c.Name == RowCapabilityProvider.FieldName);
        var result = await provider.ComputeAsync(new ComputedColumnContext
        {
            Model = Substitute.For<IDbModel>(),
            Table = table,
            Column = definition,
            Row = row,
            UserContext = userContext,
        });
        return (RowCapabilities)result!;
    }

    private static IReadOnlyDictionary<string, object?> Row(long user, long? household = null, long? profile = null)
    {
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["user_id"] = user };
        if (household is not null) row["household_id"] = household;
        if (profile is not null) row["profile_id"] = profile;
        return row;
    }

    private static IReadOnlyDictionary<string, object?> NotOwnRow(IReadOnlyDictionary<string, object?> row, int projected)
        => new Dictionary<string, object?>(row, StringComparer.OrdinalIgnoreCase) { [RowCapabilityProvider.NotOwnRowColumn] = projected };

    private static IDictionary<string, object?> Caller(int? userId, int? householdId = null, params string[] grants)
    {
        var context = new Dictionary<string, object?>
        {
            [MetadataKeys.Auth.DefaultUserIdContextKey] = userId,
            [MetadataKeys.Auth.DefaultPermissionsContextKey] = grants,
        };
        if (householdId is not null) context["household_id"] = householdId;
        return context;
    }

    private static IDictionary<string, object?> Admin(int userId)
        => new Dictionary<string, object?>
        {
            [MetadataKeys.Auth.DefaultUserIdContextKey] = userId,
            [MetadataKeys.Auth.DefaultRolesContextKey] = new[] { "admin" },
        };

    /// <summary>
    /// A table with int columns user_id / household_id / profile_id whose policy
    /// metadata is exactly the <c>key: value; key: value</c> string given, so each
    /// fact declares the whole policy it runs against.
    /// </summary>
    private static IDbTable TestTable(string metadata)
    {
        var values = metadata.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(entry => entry.Split(':', 2, StringSplitOptions.TrimEntries))
            .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.OrdinalIgnoreCase);

        var columns = new[]
        {
            new ColumnDto { ColumnName = "user_id", GraphQlName = "userId", DataType = "int" },
            new ColumnDto { ColumnName = "household_id", GraphQlName = "householdId", DataType = "int" },
            new ColumnDto { ColumnName = "profile_id", GraphQlName = "profileId", DataType = "int" },
        };
        var table = Substitute.For<IDbTable>();
        table.Columns.Returns(columns);
        table.ColumnLookup.Returns(columns.ToDictionary(c => c.ColumnName, StringComparer.OrdinalIgnoreCase));
        table.GraphQlLookup.Returns(columns.ToDictionary(c => c.GraphQlName, StringComparer.OrdinalIgnoreCase));
        table.GetMetadataValue(Arg.Any<string>()).Returns(call => values.GetValueOrDefault(call.Arg<string>()));
        return table;
    }
}
