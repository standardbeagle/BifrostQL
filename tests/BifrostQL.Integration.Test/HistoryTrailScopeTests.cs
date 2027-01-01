using System.Text.Json;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Crypto;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Integration.Test;

/// <summary>
/// What a caller reads from <c>&lt;table&gt;History</c> follows the read rules of the tracked
/// table: its <c>auto-filter</c>, tenant and policy scope the entries, and each recorded column is
/// answered as a read of the row would answer it. One set of facts, run on every dialect.
/// </summary>
public abstract class HistoryTrailScopeTestBase : IAsyncLifetime
{
    private const string TaxId = "123-45-6789";
    private EnvelopeKeyManager _keys = null!;

    protected abstract string SchemaName { get; }
    protected abstract string? SkipReason { get; }
    protected abstract IDbConnFactory Factory { get; }
    protected abstract Task CreateAsync(string purpose);
    protected abstract Task ExecAsync(string sql);
    protected abstract ValueTask DropAsync();

    /// <summary>The dialect's DDL for a table of the history contract plus <paramref name="extra"/> columns.</summary>
    protected abstract string HistoryDdl(string table, string extra = "");
    protected abstract string IdentityKey { get; }
    protected virtual string EntryTime => "2026-01-01T00:00:00Z";
    /// <summary>A <c>region</c> column the database fills from the recorded image.</summary>
    protected abstract string RegionFromImage { get; }

    public async ValueTask InitializeAsync()
    {
        if (SkipReason is not null) return;
        await CreateAsync("trail scope");
        await ExecAsync($"CREATE TABLE orders (id {IdentityKey}, region VARCHAR(20) NULL, area INT NULL, status VARCHAR(40) NULL)");
        await ExecAsync($"CREATE TABLE people (id {IdentityKey}, name VARCHAR(40) NULL, tax_id VARCHAR(400) NULL, tax_bidx VARCHAR(100) NULL, rate INT NULL, memo VARCHAR(40) NULL, deleted_at VARCHAR(40) NULL, {Quote("prämie")} INT NULL)");
        await ExecAsync(HistoryDdl("plain_trail"));
        await ExecAsync(HistoryDdl("scoped_trail", ", region VARCHAR(20) NULL, area INT NULL"));
        await ExecAsync(HistoryDdl("guarded_trail", ", " + RegionFromImage));
        _keys = new EnvelopeKeyManager(
            new ConfigRootKeyProvider(Enumerable.Range(1, FieldCipher.KeySize).Select(i => (byte)i).ToArray()),
            new InMemoryDataEncryptionKeyStore());
    }

    public async ValueTask DisposeAsync() => await DropAsync();

    // ---- entries follow the tracked table's auto-filter ----

    [Fact]
    public async Task Entries_FollowTheAutoFilter_OnInsertUpdateAndDelete()
    {
        var model = await OrdersAsync("auto-filter: region:region", "scoped_trail");
        await MutateAsync(model, """mutation { orders(insert: { region: "west", status: "open" }) }""");
        await MutateAsync(model, """mutation { orders(insert: { region: "east", status: "open" }) }""");
        await MutateAsync(model, """mutation { orders(update: { id: 1, status: "shipped" }) }""");
        await MutateAsync(model, """mutation { orders(delete: { id: 1 }) }""");

        var west = await TrailAsync(model, "orders", Claim("region", "west"));
        west.Select(Op).Should().Equal("insert", "update", "delete");
        west.Should().OnlyContain(row => RegionOf(row) == "west");
        (await TrailAsync(model, "orders", Claim("region", "east"))).Select(Op).Should().Equal("insert");
        (await TrailAsync(model, "orders", Claim("region", new[] { "east", "west" }))).Should().HaveCount(4);
        (await TrailAsync(model, "orders", Claim("region", Array.Empty<string>()))).Should().BeEmpty();
        (await TotalAsync(model, "orders", Claim("region", "east"))).Should().Be(1, "total counts the entries the caller can read");
    }

    [Fact]
    public async Task ABatchOfWrites_RecordsTheScopeOfEachRow()
    {
        var model = await OrdersAsync("auto-filter: region:region", "scoped_trail");
        await MutateAsync(model, """mutation { orders_batch(actions: [ { insert: { region: "west", status: "a" } }, { insert: { region: "east", status: "b" } } ]) }""");

        (await TrailAsync(model, "orders", Claim("region", "west"))).Select(RegionOf).Should().Equal("west");
        (await TrailAsync(model, "orders", Claim("region", "east"))).Select(RegionOf).Should().Equal("east");
    }

    [Fact]
    public async Task Alternatives_AreOred_AndAnInsertOnlyOneScopesNoRead()
    {
        var model = await OrdersAsync(
            "auto-filter: region:region | area:areas | insert-only status:status; policy-write-scope: status = {status}; policy-actions: read,create", "scoped_trail");
        var caller = new Dictionary<string, object?> { ["region"] = "west", ["areas"] = new[] { "2" }, ["status"] = "open" };
        await MutateAsync(model, """mutation { orders(insert: { region: "west", area: 1, status: "open" }) }""", caller);
        await MutateAsync(model, """mutation { orders(insert: { region: "east", area: 2, status: "open" }) }""", caller);
        await MutateAsync(model, """mutation { orders(insert: { region: "north", area: 3, status: "open" }) }""", caller);

        (await TrailAsync(model, "orders", caller)).Select(RegionOf).Should().Equal("west", "east");
    }

    [Fact]
    public async Task ACallerWithoutTheClaim_IsRefused_AndTheBypassRoleReadsAll()
    {
        var model = await OrdersAsync("auto-filter: region:region", "scoped_trail", "auto-filter-bypass-role: auditor");
        await MutateAsync(model, """mutation { orders(insert: { region: "west", status: "open" }) }""");
        await MutateAsync(model, """mutation { orders(insert: { region: "east", status: "open" }) }""");

        Refused(await QueryAsync(model, "{ ordersHistory { data { id } } }", new Dictionary<string, object?>()));
        Refused(await QueryAsync(model, "{ ordersHistory { data { id } } }", Claim("region", null)));
        (await TrailAsync(model, "orders", Claim("roles", new[] { "auditor" }))).Should().HaveCount(2);
    }

    [Fact]
    public async Task AnEntryWithoutAScopeValue_IsReadOnlyByTheBypassRole()
    {
        var model = await OrdersAsync("auto-filter: region:region", "scoped_trail", "auto-filter-bypass-role: auditor");
        await ExecAsync(EntrySql("scoped_trail", "orders", """{"id":1,"region":"west","status":"open"}""", """["status"]"""));

        (await TrailAsync(model, "orders", Claim("region", "west"))).Should().BeEmpty();
        (await TrailAsync(model, "orders", Claim("roles", new[] { "auditor" }))).Should().HaveCount(1);
    }

    [Fact]
    public async Task TheScopeIsRecorded_WhenHistoryColumnsLeavesItOut()
    {
        var model = await OrdersAsync("auto-filter: region:region; history-columns: status", "scoped_trail");
        await MutateAsync(model, """mutation { orders(insert: { region: "west", status: "open" }) }""");
        await MutateAsync(model, """mutation { orders(delete: { id: 1 }) }""");

        var west = await TrailAsync(model, "orders", Claim("region", "west"));
        west.Select(Op).Should().Equal("insert", "delete");
        Image(west[0], "after").Keys.Should().Equal("status");
        (await TrailAsync(model, "orders", Claim("region", "east"))).Should().BeEmpty();
    }

    [Fact]
    public async Task AHistoryTableWithItsOwnFilter_KeepsIt()
    {
        var model = await LoadAsync(
            $"{SchemaName}.orders {{ history: enabled; auto-filter: region:region; history-table: {SchemaName}.guarded_trail }}",
            $"{SchemaName}.guarded_trail {{ auto-filter: region:region }}",
            ":root { history-require-scope: enabled }");
        await MutateAsync(model, """mutation { orders(insert: { region: "west", status: "open" }) }""");
        await MutateAsync(model, """mutation { orders(insert: { region: "east", status: "open" }) }""");

        (await TrailAsync(model, "orders", Claim("region", "west"))).Select(RegionOf).Should().Equal("west");
        Refused(await QueryAsync(model, "{ ordersHistory { data { id } } }", new Dictionary<string, object?>()));
    }

    [Fact]
    public async Task AScopeColumnTheDatabaseComputes_IsReadAndNotWritten()
    {
        var model = await OrdersAsync("auto-filter: region:region", "guarded_trail");
        await MutateAsync(model, """mutation { orders(insert: { region: "west", status: "open" }) }""");

        (await TrailAsync(model, "orders", Claim("region", "west"))).Should().HaveCount(1);
        (await TrailAsync(model, "orders", Claim("region", "east"))).Should().BeEmpty();
    }

    [Fact]
    public async Task AHistoryTableWithoutTheScopeColumns_Loads_AndIsRefusedWhenScopeIsRequired()
    {
        var model = await OrdersAsync("auto-filter: region:region", "plain_trail");
        await MutateAsync(model, """mutation { orders(insert: { region: "west", status: "open" }) }""");
        (await TrailAsync(model, "orders", Claim("region", "west"))).Should().HaveCount(1);

        var strict = async () => await OrdersAsync("auto-filter: region:region", "plain_trail", "history-require-scope: enabled");
        (await strict.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("orders").And.Contain("auto-filter").And.Contain("region").And.Contain("plain_trail");
        (await OrdersAsync("auto-filter: region:region", "scoped_trail", "history-require-scope: enabled")).Should().NotBeNull();
    }

    [Fact]
    public async Task ATenantScope_AndSoftDeletedRows_ReadAsOnTheTable()
    {
        var tenant = await OrdersAsync("tenant-filter: area", "scoped_trail");
        await MutateAsync(tenant, """mutation { orders(insert: { area: 1, status: "open" }) }""");
        (await TrailAsync(tenant, "orders", Claim("tenant_id", "1"))).Should().HaveCount(1);
        (await TrailAsync(tenant, "orders", Claim("tenant_id", "2"))).Should().BeEmpty();

        // Any caller who can read the table can ask for its deleted rows (_includeDeleted), so their entries stay.
        var soft = await LoadAsync($"{SchemaName}.people {{ history: enabled; soft-delete: deleted_at; history-table: {SchemaName}.plain_trail }}");
        await MutateAsync(soft, """mutation { people(insert: { name: "ann" }) }""");
        await MutateAsync(soft, """mutation { people(update: { id: 1, deleted_at: "2026-01-01" }) }""");
        var kept = await QueryAsync(soft, "{ people(_includeDeleted: true) { data { id } } }", new Dictionary<string, object?>());
        Rows(kept, "people").Should().HaveCount(1);
        (await TrailAsync(soft, "people", new Dictionary<string, object?>())).Should().HaveCount(2);
    }

    // ---- a recorded column is answered as on the row ----

    [Fact]
    public async Task ABlindIndexColumn_IsInNoImageAndNoChangedColumns()
    {
        var model = await PeopleAsync(EncryptedTaxId);
        await MutateAsync(model, $$"""mutation { people(insert: { name: "ann", tax_id: "{{TaxId}}" }) }""");
        await MutateAsync(model, """mutation { people(update: { id: 1, tax_id: "987-65-4321" }) }""");
        await MutateAsync(model, """mutation { people(delete: { id: 1 }) }""");
        (await StoredAsync("SELECT COUNT(*) FROM plain_trail")).Should().Be(3);
        // An entry stored with the column in it.
        await ExecAsync(EntrySql("plain_trail", "people", """{"id":7,"name":"bob","tax_bidx":"abc123"}""", """["name","tax_bidx"]"""));

        foreach (var caller in new[] { new Dictionary<string, object?>(), Claim("roles", new[] { "compliance", "admin" }) })
        {
            var entries = await TrailAsync(model, "people", caller);
            entries.Should().HaveCount(4);
            entries.Should().OnlyContain(entry => !entry.GetRawText().Contains("tax_bidx"));
            entries.Select(Op).Should().Equal("insert", "update", "delete", "update");
            ChangedColumns(entries[0]).Should().Contain("name").And.Contain("tax_id");
            ChangedColumns(entries[1]).Should().Equal("tax_id");
            ChangedColumns(entries[2]).Should().Contain("name").And.Contain("tax_id");
            ChangedColumns(entries[3]).Should().Equal("name");
        }
    }

    [Fact]
    public async Task AHiddenColumn_IsInNoImageAndNoChangedColumns()
    {
        var model = await PeopleAsync($"{SchemaName}.people.memo {{ visibility: hidden }}");
        await ExecAsync("INSERT INTO people (name, memo) VALUES ('ann', 'private')");
        await MutateAsync(model, """mutation { people(update: { id: 1, name: "anna" }) }""");
        await ExecAsync(EntrySql("plain_trail", "people", """{"id":1,"name":"anna","memo":"private"}""", """["memo","name"]"""));

        var entries = await TrailAsync(model, "people", new Dictionary<string, object?>());
        entries.Should().HaveCount(2);
        entries.Should().OnlyContain(row => !row.GetRawText().Contains("memo") && !row.GetRawText().Contains("private"));
        Image(entries[0], "after")["name"].GetString().Should().Be("anna");
        ChangedColumns(entries[1]).Should().Equal("name");
    }

    [Theory]
    [InlineData("people.rate { read-requires: rates.view }", true)]
    [InlineData("people.rate { read-requires: rates.view; deny-mode: refuse }", false)]
    [InlineData("people { policy-read-deny: rate }", false)]
    public async Task AWithheldColumn_IsAnsweredAsOnTheRow_AndLeavesChangedColumns(string rule, bool masked)
    {
        var model = await PeopleAsync(
            $"{SchemaName}.{rule}", $"{SchemaName}.people {{ policy-actions: read,create,update,delete }}",
            ":root { policy-admin-role: admin }");
        await ExecAsync("INSERT INTO people (name, rate) VALUES ('ann', 125)");
        await MutateAsync(model, """mutation { people(update: { id: 1, name: "anna" }) }""");
        await ExecAsync(EntrySql("plain_trail", "people", """{"id":1,"name":"anna","rate":125}""", """["name","rate"]"""));

        var entries = await TrailAsync(model, "people", Claim("roles", Array.Empty<string>()));
        entries.Should().HaveCount(2);
        foreach (var entry in entries)
        {
            var after = Image(entry, "after");
            after.ContainsKey("rate").Should().Be(masked);
            if (masked) after["rate"].ValueKind.Should().Be(JsonValueKind.Null);
            ChangedColumns(entry).Should().Equal("name");
        }
        var admin = await TrailAsync(model, "people", Claim("roles", new[] { "admin" }));
        Image(admin[1], "after")["rate"].GetInt32().Should().Be(125);
        ChangedColumns(admin[1]).Should().Equal("name", "rate");
    }

    [Fact]
    public async Task AWithheldKeyOrScopeColumn_IsAnsweredAsOnTheRow()
    {
        var model = await OrdersAsync(
            "auto-filter: region:region; policy-read-deny: region,id; policy-actions: read,create,update,delete", "scoped_trail",
            "policy-admin-role: admin");
        await MutateAsync(model, """mutation { orders(insert: { region: "west", status: "open" }) }""");

        var member = Rows(await QueryAsync(model, "{ ordersHistory { data { entity_id region after } } }",
            Claim("region", "west")), "ordersHistory").Single();
        member.GetRawText().Should().NotContain("west");
        member.GetProperty("region").ValueKind.Should().Be(JsonValueKind.Null);
        Json(member.GetProperty("entity_id")).EnumerateObject().Should().BeEmpty();
        Refused(await QueryAsync(model, """{ ordersHistory(filter: { region: { _eq: "west" } }) { data { id } } }""", Claim("region", "west")));
        Refused(await QueryAsync(model, "{ ordersHistory(sort: [entity_id_asc]) { data { id } } }", Claim("region", "west")));

        var admin = Rows(await QueryAsync(model, "{ ordersHistory(sort: [region_asc]) { data { entity_id region } } }",
            new Dictionary<string, object?> { ["region"] = "west", ["roles"] = new[] { "admin" } }), "ordersHistory").Single();
        admin.GetProperty("region").GetString().Should().Be("west");
        Json(admin.GetProperty("entity_id")).GetProperty("id").GetInt32().Should().Be(1);
    }

    [Theory]
    [InlineData("""filter: { after: { _contains: "125" } }""")]
    [InlineData("""filter: { or: [ { op: { _eq: "insert" } }, { before: { _contains: "125" } } ] }""")]
    [InlineData("""filter: { changed_columns: { _contains: "rate" } }""")]
    [InlineData("sort: [after_asc]")]
    public async Task StoredImages_AreNoFilterOrSort_WhenAColumnIsWithheld(string argument)
    {
        if (SchemaName == "public") Assert.Skip("JSONB trail columns have no text filter.");
        if (this is MySqlHistoryTrailScopeTests && argument.StartsWith("filter")) Assert.Skip("JSON trail columns have no text filter.");
        var withheld = await PeopleAsync(
            $"{SchemaName}.people.rate {{ read-requires: rates.view }}",
            $"{SchemaName}.people {{ policy-actions: read,create,update,delete }}");
        var query = $$"""{ peopleHistory({{argument}}) { total data { id } } }""";
        Refused(await QueryAsync(withheld, query, Claim("roles", Array.Empty<string>())));
        (await QueryAsync(withheld, query, Claim("permissions", new[] { "rates.view" }))).Errors.Should().BeNullOrEmpty();

        Refused(await QueryAsync(await PeopleAsync(EncryptedTaxId), query, Claim("roles", new[] { "compliance" })));
        Refused(await QueryAsync(await PeopleAsync($"{SchemaName}.people.memo {{ visibility: hidden }}"), query, new Dictionary<string, object?>()));
        (await QueryAsync(await PeopleAsync(), query, new Dictionary<string, object?>())).Errors.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task AHiddenKeyColumn_IsLeftOutOfEntityId()
    {
        var model = await LoadAsync(
            $"{SchemaName}.orders {{ history: enabled; history-table: {SchemaName}.plain_trail }}",
            $"{SchemaName}.orders.id {{ visibility: hidden }}");
        await MutateAsync(model, """mutation { orders(insert: { region: "west", status: "open" }) }""");

        var entry = Rows(await QueryAsync(model, "{ ordersHistory { data { entity_id after } } }",
            new Dictionary<string, object?>()), "ordersHistory").Single();
        Json(entry.GetProperty("entity_id")).EnumerateObject().Should().BeEmpty();
        Image(entry, "after").Should().ContainKey("region").And.NotContainKey("id");
        Refused(await QueryAsync(model, "{ ordersHistory(sort: [entity_id_asc]) { data { id } } }", new Dictionary<string, object?>()));
    }

    // ---- a column guard the host registers ----

    [Fact]
    public async Task AHostColumnGuard_AnswersTheTrailAsTheRow()
    {
        _hostTransformers = new IFilterTransformer[] { new PayrollGuard("people", refused: "rate", masked: "memo") };
        var model = await PeopleAsync();
        await ExecAsync(EntrySql("plain_trail", "people", """{"id":1,"name":"ann","rate":125,"memo":"private"}""", """["name","rate","memo"]"""));

        var caller = new Dictionary<string, object?>();
        var entry = (await TrailAsync(model, "people", caller)).Single();
        var after = Image(entry, "after");
        after.Should().NotContainKey("rate");
        after["memo"].ValueKind.Should().Be(JsonValueKind.Null);
        after["name"].GetString().Should().Be("ann");
        ChangedColumns(entry).Should().Equal("name");
        Refused(await QueryAsync(model, "{ people { data { rate } } }", caller));
        Refused(await QueryAsync(model, "{ peopleHistory(sort: [after_asc]) { data { id } } }", caller));

        var payroll = (await TrailAsync(model, "people", Claim("roles", new[] { "payroll" }))).Single();
        Image(payroll, "after")["rate"].GetInt32().Should().Be(125);
        Image(payroll, "after")["memo"].GetString().Should().Be("private");
        ChangedColumns(payroll).Should().Equal("name", "rate", "memo");
    }

    [Fact]
    public async Task AHostColumnGuard_OnAKeyAndAScopeColumn_AnswersTheTrailAsTheRow()
    {
        _hostTransformers = new IFilterTransformer[] { new PayrollGuard("orders", refused: "id", masked: "region") };
        var model = await OrdersAsync("auto-filter: region:region", "scoped_trail");
        await MutateAsync(model, """mutation { orders(insert: { region: "west", status: "open" }) }""", Claim("roles", new[] { "payroll" }));

        var caller = Claim("region", "west");
        var entry = Rows(await QueryAsync(model, "{ ordersHistory { data { entity_id region after } } }", caller), "ordersHistory").Single();
        Json(entry.GetProperty("entity_id")).EnumerateObject().Should().BeEmpty();
        entry.GetProperty("region").ValueKind.Should().Be(JsonValueKind.Null);
        entry.GetRawText().Should().NotContain("west");
        Refused(await QueryAsync(model, "{ ordersHistory(sort: [entity_id_asc]) { data { id } } }", caller));
        Refused(await QueryAsync(model, """{ ordersHistory(filter: { region: { _eq: "west" } }) { data { id } } }""", caller));
    }

    [Fact]
    public async Task AHostColumnGuard_IsAskedUnderAHostsOwnTransformerService()
    {
        _hostTransformers = new IFilterTransformer[] { new PayrollGuard("people", refused: "rate", masked: "memo") };
        _ownTransformerService = true;
        var model = await PeopleAsync();
        await ExecAsync(EntrySql("plain_trail", "people", """{"id":1,"name":"ann","rate":125}""", """["name","rate"]"""));

        var caller = new Dictionary<string, object?>();
        Refused(await QueryAsync(model, "{ people { data { rate } } }", caller));
        var entry = (await TrailAsync(model, "people", caller)).Single();
        Image(entry, "after").Should().ContainKey("name").And.NotContainKey("rate");
        ChangedColumns(entry).Should().Equal("name");
        Refused(await QueryAsync(model, "{ peopleHistory(sort: [after_asc]) { data { id } } }", caller));
    }

    // ---- an update of withheld columns only ----

    [Fact]
    public async Task AnUpdateOfWithheldColumnsOnly_IsNoEntry_AndTheBypassRoleReadsIt()
    {
        var model = await PeopleAsync(
            $"{SchemaName}.people.rate {{ read-requires: rates.view }}",
            $"{SchemaName}.people.prämie {{ read-requires: rates.view }}",
            $"{SchemaName}.people {{ policy-actions: read,create,update,delete }}",
            ":root { auto-filter-bypass-role: auditor }");
        var bonus = model.GetTableFromDbName("people").ColumnLookup["prämie"].GraphQlName;
        var writer = Claim("permissions", new[] { "rates.view" });
        await MutateAsync(model, """mutation { people(insert: { name: "ann", rate: 1 }) }""", writer);
        await MutateAsync(model, """mutation { people(update: { id: 1, rate: 2 }) }""", writer);
        await MutateAsync(model, $"mutation {{ people(update: {{ id: 1, {bonus}: 5 }}) }}", writer);
        await MutateAsync(model, $"mutation {{ people(update: {{ id: 1, rate: 3, {bonus}: 6 }}) }}", writer);
        await MutateAsync(model, """mutation { people(update: { id: 1, name: "anna", rate: 4 }) }""", writer);
        await ExecAsync(EntrySql("plain_trail", "people", """{"id":1,"name":"anna"}""", "[]"));
        await ExecAsync(EntrySql("plain_trail", "people", """{"id":1,"former":"x"}""", """["former"]"""));

        var member = Claim("roles", Array.Empty<string>());
        var entries = await TrailAsync(model, "people", member);
        entries.Select(Op).Should().Equal("insert", "update", "update", "update");
        ChangedColumns(entries[1]).Should().Equal("name");
        ChangedColumns(entries[2]).Should().BeEmpty("an entry that names no column withholds none");
        ChangedColumns(entries[3]).Should().Equal("former");
        (await TotalAsync(model, "people", member)).Should().Be(4);
        Rows(await QueryAsync(model, "{ peopleHistory(sort: [id_asc], limit: 2) { data { id } } }", member), "peopleHistory")
            .Should().HaveCount(2, "a page holds entries the caller reads");

        (await TotalAsync(model, "people", writer)).Should().Be(7);
        var auditor = await TrailAsync(model, "people", Claim("roles", new[] { "auditor" }));
        auditor.Should().HaveCount(7);
        ChangedColumns(auditor[1]).Should().BeEmpty();
    }

    // ---- fixture ----

    private IFilterTransformer[] _hostTransformers = Array.Empty<IFilterTransformer>();
    private bool _ownTransformerService;

    /// <summary>A host's own service around the shipped one, as a host that times queries registers it.</summary>
    private sealed class OwnTransformerService(IQueryTransformerService inner) : IQueryTransformerService
    {
        public ValueTask PrepareAsync(IDbModel model, CancellationToken cancellationToken = default) => inner.PrepareAsync(model, cancellationToken);
        public void ApplyTransformers(GqlObjectQuery query, IDbModel model, IDictionary<string, object?> userContext) =>
            inner.ApplyTransformers(query, model, userContext);
    }

    /// <summary>Host code: one column refused and one masked for everyone but the payroll role.</summary>
    private sealed class PayrollGuard(string table, string refused, string masked) : IFilterTransformer, IColumnReadGuard
    {
        public int Priority => 200;
        public bool AppliesTo(IDbTable candidate, QueryTransformContext context) => false;
        public TableFilter? GetAdditionalFilter(IDbTable candidate, QueryTransformContext context) => null;

        public void AssertColumnsReadable(IDbTable candidate, IEnumerable<string> columns, QueryTransformContext context)
        {
            if (Guards(candidate, context) && columns.Contains(refused, StringComparer.OrdinalIgnoreCase))
                throw new BifrostExecutionError("Not permitted.") { ErrorCode = BifrostExecutionError.AccessDeniedCode };
        }

        public IReadOnlySet<string> MaskedColumns(IDbTable candidate, IEnumerable<string> columns, QueryTransformContext context) =>
            columns.Where(c => Guards(candidate, context) && string.Equals(c, masked, StringComparison.OrdinalIgnoreCase)).ToHashSet();

        private bool Guards(IDbTable candidate, QueryTransformContext context) =>
            candidate.DbName == table
            && !(context.UserContext.TryGetValue("roles", out var roles) && roles is string[] held && held.Contains("payroll"));
    }

    private string EncryptedTaxId =>
        $"{SchemaName}.people.tax_id {{ encrypt: aes-256-gcm; key-ref: config:pii; mask: last4; unmask-role: compliance; blind-index: tax_bidx }}";

    private Task<IDbModel> OrdersAsync(string rules, string trail, string root = "") => LoadAsync(
        $"{SchemaName}.orders {{ history: enabled; {rules} }}", $":root {{ history-table: {SchemaName}.{trail}; {root} }}");

    private Task<IDbModel> PeopleAsync(params string[] rules) => LoadAsync(
        rules.Append($"{SchemaName}.people {{ history: enabled }}").Append($":root {{ history-table: {SchemaName}.plain_trail }}").ToArray());

    private async Task<IDbModel> LoadAsync(params string[] metadata)
    {
        Assert.SkipWhen(SkipReason is not null, SkipReason ?? "");
        return await new DbModelLoader(Factory, new MetadataLoader(metadata)).LoadAsync();
    }

    private string EntrySql(string trail, string table, string after, string changed) =>
        $"INSERT INTO {trail} (entity, entity_id, op, changed_at, {Quote("after")}, changed_columns) " +
        $"VALUES ('{SchemaName}.{table}', '{{\"id\":1}}', 'update', '{EntryTime}', '{after}', '{changed}')";

    private string Quote(string name) => Factory.Dialect.EscapeIdentifier(name);

    private async Task<long> StoredAsync(string sql)
    {
        await using var connection = Factory.GetConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private async Task MutateAsync(IDbModel model, string mutation, IDictionary<string, object?>? caller = null) =>
        (await QueryAsync(model, mutation, caller ?? new Dictionary<string, object?>())).Errors.Should().BeNullOrEmpty();

    private async Task<ExecutionResult> QueryAsync(IDbModel model, string query, IDictionary<string, object?> caller)
    {
        var schema = DbSchema.FromModel(model);
        var hook = new HistoryMutationHook();
        var services = new ServiceCollection();
        services.AddSingleton(_keys);
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[] { new EncryptOnWriteMutationTransformer() },
        });
        services.AddSingleton(new BeforeCommitMutationHooks(new IBeforeCommitMutationHook[] { hook }));
        services.AddSingleton(new InTransactionMutationHooks(new IInTransactionMutationHook[] { hook }));
        var transformers = new FilterTransformersWrap
        {
            Transformers = new IFilterTransformer[]
            {
                new TenantFilterTransformer(), new AutoFilterTransformer(), new PolicyFilterTransformer(), new SoftDeleteFilterTransformer(),
            }.Concat(_hostTransformers).ToArray(),
        };
        services.AddSingleton<IFilterTransformers>(transformers);
        await using var provider = services.BuildServiceProvider();
        IQueryTransformerService reads = new QueryTransformerService(transformers, _keys);
        if (_ownTransformerService)
            reads = new OwnTransformerService(reads);
        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.RequestServices = provider;
            options.UserContext = caller;
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = Factory,
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, reads),
            });
        });
    }

    private async Task<List<JsonElement>> TrailAsync(IDbModel model, string table, IDictionary<string, object?> caller) =>
        Rows(await QueryAsync(model, $"{{ {table}History(sort: [id_asc]) {{ data {{ id op before after changed_columns }} }} }}", caller), table + "History");

    private async Task<int> TotalAsync(IDbModel model, string table, IDictionary<string, object?> caller) =>
        Field(await QueryAsync(model, $"{{ {table}History {{ total }} }}", caller), table + "History").GetProperty("total").GetInt32();

    private static JsonElement Field(ExecutionResult result, string field)
    {
        result.Errors.Should().BeNullOrEmpty();
        return JsonDocument.Parse(new GraphQLSerializer().Serialize(result)).RootElement.GetProperty("data").GetProperty(field).Clone();
    }

    private static List<JsonElement> Rows(ExecutionResult result, string field) =>
        Field(result, field).GetProperty("data").EnumerateArray().ToList();

    private static void Refused(ExecutionResult result)
    {
        result.Errors.Should().NotBeNullOrEmpty();
        new GraphQLSerializer().Serialize(result).Should().Contain(BifrostExecutionError.AccessDeniedCode);
    }

    // A JSONB trail column answers parsed JSON, a text one its string.
    private static JsonElement Json(JsonElement cell) =>
        cell.ValueKind == JsonValueKind.String ? JsonDocument.Parse(cell.GetString()!).RootElement : cell;

    private static Dictionary<string, JsonElement> Image(JsonElement row, string column) =>
        Json(row.GetProperty(column)).EnumerateObject().ToDictionary(p => p.Name, p => p.Value);

    private static string[] ChangedColumns(JsonElement row) =>
        Json(row.GetProperty("changed_columns")).EnumerateArray().Select(c => c.GetString()!).ToArray();

    private static string Op(JsonElement row) => row.GetProperty("op").GetString()!;

    private static string? RegionOf(JsonElement row) =>
        Image(row, row.GetProperty("after").ValueKind == JsonValueKind.Null ? "before" : "after")["region"].GetString();

    private static Dictionary<string, object?> Claim(string name, object? value) => new() { [name] = value };
}

public sealed class SqliteHistoryTrailScopeTests : HistoryTrailScopeTestBase
{
    private readonly string _connectionString = $"Data Source=trail_scope_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private Microsoft.Data.Sqlite.SqliteConnection _open = null!;

    protected override string SchemaName => "main";
    protected override string? SkipReason => null;
    protected override IDbConnFactory Factory => new BifrostQL.Sqlite.SqliteDbConnFactory(_connectionString);
    protected override string IdentityKey => "INTEGER PRIMARY KEY";
    protected override string RegionFromImage => "region TEXT GENERATED ALWAYS AS (json_extract(COALESCE(after, before), '$.region')) VIRTUAL";

    protected override async Task CreateAsync(string purpose)
    {
        _open = new Microsoft.Data.Sqlite.SqliteConnection(_connectionString);
        await _open.OpenAsync();
    }

    protected override async Task ExecAsync(string sql)
    {
        await using var command = new Microsoft.Data.Sqlite.SqliteCommand(sql, _open);
        await command.ExecuteNonQueryAsync();
    }

    protected override ValueTask DropAsync() => _open.DisposeAsync();

    protected override string HistoryDdl(string table, string extra = "") =>
        $"""
        CREATE TABLE {table} (id INTEGER PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT NULL,
            changed_at TEXT NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL{extra})
        """;
}

/// <summary>The facts on a database server, in a database of the test's own.</summary>
public abstract class ServerHistoryTrailScopeTestBase(TestEngine engine) : HistoryTrailScopeTestBase
{
    private TestDatabase? _database;

    protected string ConnectionString => _database!.ConnectionString;
    protected override string? SkipReason => TestDatabases.IsConfigured(engine) ? null : TestDatabases.NotConfiguredReason(engine);
    protected override async Task CreateAsync(string purpose) => _database = await TestDatabases.CreateAsync(engine, purpose);
    protected override Task ExecAsync(string sql) => _database!.ExecuteAsync(sql);
    protected override async ValueTask DropAsync()
    {
        if (_database is not null) await _database.DisposeAsync();
    }
}

public sealed class PostgresHistoryTrailScopeTests() : ServerHistoryTrailScopeTestBase(TestEngine.Postgres)
{
    protected override string SchemaName => "public";
    protected override IDbConnFactory Factory => new BifrostQL.Ngsql.PostgresDbConnFactory(ConnectionString);
    protected override string IdentityKey => "SERIAL PRIMARY KEY";
    protected override string RegionFromImage => "region TEXT GENERATED ALWAYS AS (COALESCE(after, before) ->> 'region') STORED";

    protected override string HistoryDdl(string table, string extra = "") =>
        $"""
        CREATE TABLE {table} (id BIGSERIAL PRIMARY KEY, entity TEXT NOT NULL, entity_id JSONB NOT NULL, op TEXT NOT NULL, actor TEXT NULL,
            changed_at TIMESTAMPTZ NOT NULL, before JSONB NULL, after JSONB NULL, changed_columns JSONB NULL{extra})
        """;
}

public sealed class SqlServerHistoryTrailScopeTests() : ServerHistoryTrailScopeTestBase(TestEngine.SqlServer)
{
    protected override string SchemaName => "dbo";
    protected override IDbConnFactory Factory => new BifrostQL.SqlServer.SqlServerDbConnFactory(ConnectionString);
    protected override string IdentityKey => "INT IDENTITY(1,1) PRIMARY KEY";
    protected override string RegionFromImage => "region AS JSON_VALUE(COALESCE([after], [before]), '$.region')";

    protected override string HistoryDdl(string table, string extra = "") =>
        $"""
        CREATE TABLE {table} (id BIGINT IDENTITY(1,1) PRIMARY KEY, entity NVARCHAR(200) NOT NULL, entity_id NVARCHAR(400) NOT NULL,
            op NVARCHAR(20) NOT NULL, actor NVARCHAR(200) NULL, changed_at DATETIME2 NOT NULL, [before] NVARCHAR(MAX) NULL,
            [after] NVARCHAR(MAX) NULL, changed_columns NVARCHAR(MAX) NULL{extra})
        """;
}

public sealed class MySqlHistoryTrailScopeTests() : ServerHistoryTrailScopeTestBase(TestEngine.MySql)
{
    protected override string SchemaName => SkipReason is null
        ? new MySqlConnector.MySqlConnectionStringBuilder(ConnectionString).Database : "mysql";
    protected override IDbConnFactory Factory => new BifrostQL.MySql.MySqlDbConnFactory(ConnectionString);
    protected override string IdentityKey => "INT AUTO_INCREMENT PRIMARY KEY";
    protected override string EntryTime => "2026-01-01 00:00:00";
    protected override string RegionFromImage =>
        "region VARCHAR(20) GENERATED ALWAYS AS (JSON_UNQUOTE(JSON_EXTRACT(COALESCE(`after`, `before`), '$.region'))) STORED";

    protected override string HistoryDdl(string table, string extra = "") =>
        $"""
        CREATE TABLE {table} (id BIGINT AUTO_INCREMENT PRIMARY KEY, entity VARCHAR(200) NOT NULL, entity_id VARCHAR(400) NOT NULL,
            op VARCHAR(20) NOT NULL, actor VARCHAR(200) NULL, changed_at DATETIME(6) NOT NULL, `before` JSON NULL,
            `after` JSON NULL, changed_columns JSON NULL{extra})
        """;
}
