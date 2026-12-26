using System.Diagnostics;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.DataTools.ViewDiff;
using BifrostQL.UI.NativeBridge;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.DataTools;

/// <summary>
/// The data tools on all four engines over the standard fixture plus <see cref="DataToolsSeed"/>
/// (spec "G tests"): column search across 300 tables, the inferred-link orphan, the duplicated
/// email, exact null counts, and the raw-vs-API diff of a soft-deleting table.
/// </summary>
public sealed class DataToolsIntegrationTests : IClassFixture<DataToolsIntegrationTests.Databases>
{
    public sealed record Fixture(DbaTestDb Db, IDbModel Model);

    /// <summary>
    /// The tools only read, so each engine's database is seeded once. A test that needs one more
    /// table adds it under a name of its own and reads the model again.
    /// </summary>
    public sealed class Databases : SharedDbaTestDbs<Fixture>
    {
        protected override string Purpose => "datatools";

        protected override async Task<Fixture> SeedAsync(DbaTestDb db)
        {
            await DataToolsSeed.SeedAsync(db);
            return new Fixture(db, await DataToolsSeed.ModelAsync(db));
        }
    }

    private readonly Databases _databases;

    public DataToolsIntegrationTests(Databases databases) => _databases = databases;

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Column_search_finds_email_across_300_tables_and_honours_the_family_filter_and_the_window(BifrostDbProvider engine)
    {
        var (db, model) = await _databases.GetAsync(engine);
        var session = await db.SessionAsync();
        var search = session.Provider.ColumnSearch;

        var watch = Stopwatch.StartNew();
        var all = await search.SearchAsync(session, model,
            new DbaColumnSearchRequest("email", "contains", new HashSet<string>(), null, true, 500), CancellationToken.None);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2), "a column search over 300 tables answers at palette speed");

        all.Status.Should().Be(DbaStatus.Ok);
        var hits = all.Data!.Rows;
        var genTables = hits.Where(h => h.Table.StartsWith("gen_t", StringComparison.Ordinal)).Select(h => h.Table).ToList();
        genTables.Should().HaveCount(DataToolsSeed.GeneratedTables / DataToolsSeed.EmailEvery)
            .And.OnlyContain(t => int.Parse(t.Substring(5), System.Globalization.CultureInfo.InvariantCulture) % DataToolsSeed.EmailEvery == 0);
        hits.Should().Contain(h => h.Table == "contacts" && h.Column == "email" && h.Family == "text" && h.InModel && !h.HiddenInApi);
        hits.Should().Contain(h => h.Table == "customers" && h.Column == "email");
        all.Data.Truncated.Should().BeFalse();

        // The window: a limit below the hit count keeps exactly that many and says so.
        var window = await search.SearchAsync(session, model,
            new DbaColumnSearchRequest("email", "contains", new HashSet<string>(), null, true, 3), CancellationToken.None);
        window.Data!.Rows.Should().HaveCount(3);
        window.Data.Truncated.Should().BeTrue();

        // A hidden column dropped after the read still filled the statement's window: notes.secret
        // (hidden) and vault_a.secret_code fill limit 1 + sentinel, vault_b.secret_code lies past it.
        var pastHidden = await search.SearchAsync(session, model,
            new DbaColumnSearchRequest("secret", "contains", new HashSet<string>(), null, false, 1), CancellationToken.None);
        pastHidden.Data!.Rows.Should().ContainSingle().Which.Table.Should().Be("vault_a");
        pastHidden.Data.Truncated.Should().BeTrue("vault_b.secret_code matches too and was never read");

        // The family filter: "id" matches int keys and the text product_id/tenant_id are int too;
        // asking for binary finds only files.data under "data".
        var binary = await search.SearchAsync(session, model,
            new DbaColumnSearchRequest("data", "exact", new HashSet<string> { "binary" }, null, true, 50), CancellationToken.None);
        binary.Data!.Rows.Should().ContainSingle().Which.Should().Match<DbaColumnHit>(h => h.Table == "files" && h.Family == "binary");
        var textOnly = await search.SearchAsync(session, model,
            new DbaColumnSearchRequest("data", "exact", new HashSet<string> { "text" }, null, true, 50), CancellationToken.None);
        textOnly.Data!.Rows.Should().BeEmpty();

        // The model's view: a hidden column says so, a label rides along, an inferred link is the FK target.
        var secret = await search.SearchAsync(session, model,
            new DbaColumnSearchRequest("secret", "exact", new HashSet<string>(), null, true, 10), CancellationToken.None);
        secret.Data!.Rows.Should().ContainSingle(h => h.Table == "notes").Which.HiddenInApi.Should().BeTrue();
        var hiddenLeftOut = await search.SearchAsync(session, model,
            new DbaColumnSearchRequest("secret", "exact", new HashSet<string>(), null, false, 10), CancellationToken.None);
        hiddenLeftOut.Data!.Rows.Should().NotContain(h => h.Table == "notes");
        var body = await search.SearchAsync(session, model,
            new DbaColumnSearchRequest("body", "exact", new HashSet<string>(), null, true, 10), CancellationToken.None);
        body.Data!.Rows.Should().ContainSingle(h => h.Table == "notes").Which.Label.Should().Be("Note text");
        var productId = await search.SearchAsync(session, model,
            new DbaColumnSearchRequest("product_id", "exact", new HashSet<string>(), null, true, 10), CancellationToken.None);
        productId.Data!.Rows.Should().ContainSingle(h => h.Table == "sales").Which.FkTo.Should().Be(new DbaColumnRef(DataToolsSeed.Schema(db), "products", "id"));
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Orphans_reports_the_inferred_link_value_17_and_skips_enforced_constraints(BifrostDbProvider engine)
    {
        var (db, model) = await _databases.GetAsync(engine);
        var session = await db.SessionAsync();
        var request = new DbaFindOrphansRequest(DataToolsSeed.Schema(db), null, "both", false, 50);

        var result = await session.Provider.Finders.FindOrphansAsync(session, DataToolsBridgeHandlers.OrphanLinks(model, request), request, CancellationToken.None);

        result.Status.Should().Be(DbaStatus.Ok);
        var sales = result.Data!.Links.Should().ContainSingle(l => l.Child.Name == "sales" && l.Parent.Name == "products").Subject;
        sales.Source.Should().Be("inferred");
        sales.Skipped.Should().BeNull();
        sales.OrphanValues.Should().ContainSingle().Which.Should().Match<DbaOrphanValue>(v =>
            Convert.ToInt64(v.Values.Single(), System.Globalization.CultureInfo.InvariantCulture) == DataToolsSeed.OrphanProductId && v.Count == 2);
        sales.OrphanRows.Should().Be(2, "the NULL product_id is no orphan");

        var ordersToCustomers = result.Data.Links.Should().ContainSingle(l => l.Child.Name == "orders" && l.Parent.Name == "customers").Subject;
        ordersToCustomers.Source.Should().Be("constraint");
        if (engine == BifrostDbProvider.Sqlite)
            ordersToCustomers.Skipped.Should().BeNull("SQLite does not prove stored rows obey a declared key");
        else
            ordersToCustomers.Skipped.Should().NotBeNull("the database enforces it");
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Duplicates_reports_the_email_group_with_its_two_keys(BifrostDbProvider engine)
    {
        var (db, model) = await _databases.GetAsync(engine);
        var session = await db.SessionAsync();
        var table = DataToolsBridgeHandlers.ResolveTable(model, DataToolsSeed.Schema(db), "contacts", "test");
        var email = DataToolsBridgeHandlers.ResolveColumns(table, ["email"], "test");

        var strict = await session.Provider.Finders.FindDuplicatesAsync(session, table, email,
            new DbaFindDuplicatesRequest(DataToolsSeed.Schema(db), "contacts", ["email"], false, 50), CancellationToken.None);
        var group = strict.Data!.Groups.Should().ContainSingle().Subject;
        group.Values.Should().Equal(DataToolsSeed.DuplicateEmail);
        group.Count.Should().Be(2);
        group.SampleKeys.Should().Equal("2", "4");
        strict.Data.TotalGroups.Should().Be(1);
        strict.Data.TotalRows.Should().Be(2);

        // NULLs equal: the two NULL emails are a group too.
        var loose = await session.Provider.Finders.FindDuplicatesAsync(session, table, email,
            new DbaFindDuplicatesRequest(DataToolsSeed.Schema(db), "contacts", ["email"], true, 50), CancellationToken.None);
        loose.Data!.Groups.Should().HaveCount(2).And.Contain(g => g.Values.Single() == null && g.SampleKeys.SequenceEqual(new[] { "5", "6" }));

        var window = await session.Provider.Finders.FindDuplicatesAsync(session, table, email,
            new DbaFindDuplicatesRequest(DataToolsSeed.Schema(db), "contacts", ["email"], true, 1), CancellationToken.None);
        window.Data!.Groups.Should().HaveCount(1);
        window.Data.Truncated.Should().BeTrue();
        window.Data.TotalGroups.Should().Be(2);
    }

    [SkippableTheory]
    [InlineData(BifrostDbProvider.SqlServer, "xml")]
    [InlineData(BifrostDbProvider.PostgreSql, "json")]
    public async Task Duplicates_on_a_type_the_engine_cannot_group_says_so_in_words(BifrostDbProvider engine, string type)
    {
        // H-07: SQL Server answered "The XML data type cannot be compared or sorted…" raw.
        var (db, _) = await _databases.GetAsync(engine);
        await db.ExecuteAsync($"CREATE TABLE docs (id int NOT NULL PRIMARY KEY, doc {type} NULL, title varchar(20) NULL)");
        await db.ExecuteAsync("INSERT INTO docs (id, doc, title) VALUES (1, NULL, 'a'), (2, NULL, 'a')");
        var model = await DataToolsSeed.ModelAsync(db);
        var session = await db.SessionAsync();
        var table = DataToolsBridgeHandlers.ResolveTable(model, DataToolsSeed.Schema(db), "docs", "test");

        var refused = await session.Provider.Finders.FindDuplicatesAsync(session, table, DataToolsBridgeHandlers.ResolveColumns(table, ["doc"], "test"),
            new DbaFindDuplicatesRequest(DataToolsSeed.Schema(db), "docs", ["doc"], true, 50), CancellationToken.None);

        refused.Data.Should().BeNull();
        refused.Unavailable!.Code.Should().Be(DbaReasonCode.NotApplicable);
        refused.Unavailable.Sentence.Should().StartWith("The database cannot compare or group doc (");

        // Control: a groupable column on the same table still finds its duplicate.
        var titles = await session.Provider.Finders.FindDuplicatesAsync(session, table, DataToolsBridgeHandlers.ResolveColumns(table, ["title"], "test"),
            new DbaFindDuplicatesRequest(DataToolsSeed.Schema(db), "docs", ["title"], false, 50), CancellationToken.None);
        titles.Data!.TotalGroups.Should().Be(1);
    }

    [SkippableTheory]
    [InlineData(BifrostDbProvider.SqlServer, "float")]
    [InlineData(BifrostDbProvider.PostgreSql, "double precision")]
    [InlineData(BifrostDbProvider.MySql, "double")]
    public async Task Profile_of_values_near_the_float_range_keeps_the_range_and_drops_only_the_mean(BifrostDbProvider engine, string type)
    {
        // H-20: AVG(x * x) over 1e300 overflows; the column got "cannot be compared or grouped".
        var (db, _) = await _databases.GetAsync(engine);
        await db.ExecuteAsync($"CREATE TABLE huge (id int NOT NULL PRIMARY KEY, v {type} NULL)");
        await db.ExecuteAsync("INSERT INTO huge (id, v) VALUES (1, 1e300), (2, 2e300), (3, -1e300), (4, 5)");
        var model = await DataToolsSeed.ModelAsync(db);
        var session = await db.SessionAsync();
        var table = DataToolsBridgeHandlers.ResolveTable(model, DataToolsSeed.Schema(db), "huge", "test");

        var profile = await session.Provider.Finders.ProfileAsync(session, table, table.Columns.ToList(),
            new DbaProfileColumnsRequest(DataToolsSeed.Schema(db), "huge", null, "full", 40), CancellationToken.None);

        var v = profile.Data!.Columns.Single(c => c.Column == "v");
        v.Note.Should().BeNull();
        Convert.ToDouble(v.Max, System.Globalization.CultureInfo.InvariantCulture).Should().Be(2e300);
        Convert.ToDouble(v.Min, System.Globalization.CultureInfo.InvariantCulture).Should().Be(-1e300);
        v.Distinct.Should().Be(4);
        v.Stddev.Should().BeNull();
    }

    [SkippableTheory]
    [InlineData(BifrostDbProvider.SqlServer, "decimal(38,0)")]
    [InlineData(BifrostDbProvider.PostgreSql, "numeric(40,0)")]
    [InlineData(BifrostDbProvider.MySql, "decimal(65,0)")]
    public async Task Profile_of_a_number_wider_than_decimal_keeps_its_exact_range(BifrostDbProvider engine, string type)
    {
        // GetValue (and ExecuteScalar) threw for 2 * 10^37: no System.Decimal holds 38 digits.
        var (db, _) = await _databases.GetAsync(engine);
        await db.ExecuteAsync($"CREATE TABLE wide (id int NOT NULL PRIMARY KEY, v {type} NULL)");
        await db.ExecuteAsync("INSERT INTO wide (id, v) VALUES (1, 10000000000000000000000000000000000000), " +
                              "(2, 20000000000000000000000000000000000000), (3, 5)");
        var model = await DataToolsSeed.ModelAsync(db);
        var session = await db.SessionAsync();
        var table = DataToolsBridgeHandlers.ResolveTable(model, DataToolsSeed.Schema(db), "wide", "test");

        var profile = await session.Provider.Finders.ProfileAsync(session, table, table.Columns.ToList(),
            new DbaProfileColumnsRequest(DataToolsSeed.Schema(db), "wide", null, "full", 40), CancellationToken.None);

        var v = profile.Data!.Columns.Single(c => c.Column == "v");
        v.Note.Should().BeNull();
        v.Max.Should().Be("20000000000000000000000000000000000000");
        v.Min.Should().Be(5L);
        v.Distinct.Should().Be(3);
        v.P50.Should().Be(1e37);
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Profile_gives_exact_null_counts_and_per_family_statistics(BifrostDbProvider engine)
    {
        var (db, model) = await _databases.GetAsync(engine);
        var session = await db.SessionAsync();

        var contacts = DataToolsBridgeHandlers.ResolveTable(model, DataToolsSeed.Schema(db), "contacts", "test");
        var profile = await session.Provider.Finders.ProfileAsync(session, contacts, contacts.Columns.ToList(),
            new DbaProfileColumnsRequest(DataToolsSeed.Schema(db), "contacts", null, "full", 40), CancellationToken.None);
        profile.Data!.Rows.Should().Be(6);
        profile.Data.Sampled.Should().BeFalse();
        var email = profile.Data.Columns.Single(c => c.Column == "email");
        email.Nulls.Should().Be(2);
        email.Distinct.Should().Be(3);
        email.TopValues.First().Should().Be(new DbaTopValue(DataToolsSeed.DuplicateEmail, 2));
        email.Note.Should().BeNull();

        var sales = DataToolsBridgeHandlers.ResolveTable(model, DataToolsSeed.Schema(db), "sales", "test");
        var salesProfile = await session.Provider.Finders.ProfileAsync(session, sales, sales.Columns.ToList(),
            new DbaProfileColumnsRequest(DataToolsSeed.Schema(db), "sales", null, "full", 40), CancellationToken.None);
        var qty = salesProfile.Data!.Columns.Single(c => c.Column == "qty");
        qty.Nulls.Should().Be(0);
        qty.Mean.Should().BeApproximately(2.0, 1e-9);
        qty.P50.Should().Be(1);
        qty.Histogram.Sum().Should().Be(5);
        salesProfile.Data.Columns.Single(c => c.Column == "product_id").Nulls.Should().Be(1);

        var files = DataToolsBridgeHandlers.ResolveTable(model, DataToolsSeed.Schema(db), "files", "test");
        var filesProfile = await session.Provider.Finders.ProfileAsync(session, files, files.Columns.ToList(),
            new DbaProfileColumnsRequest(DataToolsSeed.Schema(db), "files", null, "full", 40), CancellationToken.None);
        var data = filesProfile.Data!.Columns.Single(c => c.Column == "data");
        data.Family.Should().Be("binary");
        data.Nulls.Should().Be(1);
        data.MaxLength.Should().Be(DataToolsSeed.PdfHex.Length / 2);
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task View_diff_marks_the_deleted_row_and_the_hidden_column_and_its_sql_differs_by_the_soft_delete_predicate(BifrostDbProvider engine)
    {
        var (db, _) = await _databases.GetAsync(engine);
        await using var host = DataToolsSeed.Host(db);
        var model = await DataToolsSeed.HostModelAsync(host);
        var session = await db.SessionAsync();
        var notes = DataToolsBridgeHandlers.ResolveTable(model, DataToolsSeed.Schema(db), "notes", "test");

        var diff = await new ViewDiffService(host).DiffAsync(session, model, notes,
            new DbaViewDiffRequest(DataToolsSeed.Schema(db), "notes", null, 100, 0), CancellationToken.None);

        diff.Status.Should().Be(DbaStatus.Ok);
        var d = diff.Data!;
        d.ApiRefusal.Should().BeNull();
        d.Rows.Select(r => (r.Key, r.InApi, r.Reason)).Should().Equal(("1", true, null), ("2", false, "soft-deleted"), ("3", true, null));
        d.Columns.Single(c => c.Name == "secret").Reason.Should().Be("hidden");
        d.Columns.Single(c => c.Name == "body").Reason.Should().Be("label");
        d.Columns.Single(c => c.Name == "body").Api!.Label.Should().Be("Note text");
        d.Rows.Where(r => r.InApi).Should().OnlyContain(r => r.DiffCells.Count == 0, "a served row reads the same on both sides");
        d.AppliedRules.Should().Contain(r => r.Key == MetadataKeys.SoftDelete.Column && r.Value == "deleted_at");

        // The API's SQL carries the soft-delete predicate; the raw read has no WHERE at all.
        var deletedAt = session.Dialect.EscapeIdentifier("deleted_at");
        d.Sql.Api.Should().MatchRegex($@"{System.Text.RegularExpressions.Regex.Escape(deletedAt)}\s+IS\s+NULL");
        d.Sql.Raw.Should().NotContain("WHERE");
        d.Sql.Raw.Should().Contain(session.Dialect.EscapeIdentifier("secret"), "the raw side reads the hidden column");
        d.Sql.Api.Should().NotContain(session.Dialect.EscapeIdentifier("secret"));
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task View_diff_of_a_tenant_table_without_a_tenant_reports_the_rule_not_an_error(BifrostDbProvider engine)
    {
        var (db, _) = await _databases.GetAsync(engine);
        await using var host = DataToolsSeed.Host(db);
        var model = await DataToolsSeed.HostModelAsync(host);
        var session = await db.SessionAsync();
        var docs = DataToolsBridgeHandlers.ResolveTable(model, DataToolsSeed.Schema(db), "tenant_docs", "test");

        var diff = await new ViewDiffService(host).DiffAsync(session, model, docs,
            new DbaViewDiffRequest(DataToolsSeed.Schema(db), "tenant_docs", null, 100, 0), CancellationToken.None);

        diff.Data!.ApiRefusal.Should().Be(DiffReasoner.TenantRefusalEffect);
        diff.Data.AppliedRules.Should().Contain(r => r.Key == MetadataKeys.Security.TenantFilter && r.Effect == DiffReasoner.TenantRefusalEffect);
        diff.Data.Rows.Should().HaveCount(2).And.OnlyContain(r => r.InRaw && !r.InApi);
    }
}
