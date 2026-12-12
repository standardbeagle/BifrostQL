using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.DataTools.Search;
using BifrostQL.Dba.Session;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.DataTools;

/// <summary>
/// The whole-database search on all four engines over the standard fixture, <see cref="DataToolsSeed"/>
/// and one object of every kind the engine has (<see cref="ObjectsSql"/>): one fact per kind, the
/// definition and comment reads, the content search with its keys, hidden columns, the per-table
/// row cap, the size gate and its <c>in:</c> bypass, and the time budget.
/// </summary>
public sealed class SearchIntegrationTests
{
    /// <summary>One of each object kind, test-authored text only. MySQL has no sequences or user types.</summary>
    public static IReadOnlyList<string> ObjectsSql(BifrostDbProvider engine) => engine switch
    {
        BifrostDbProvider.SqlServer =>
        [
            "CREATE VIEW kept_notes AS SELECT id, body FROM notes WHERE deleted_at IS NULL",
            "CREATE INDEX ix_contacts_email ON contacts (email)",
            "CREATE PROCEDURE refresh_contacts AS UPDATE contacts SET email = email WHERE id = 0",
            "CREATE FUNCTION contact_count() RETURNS int AS BEGIN RETURN (SELECT COUNT(*) FROM contacts) END",
            "CREATE TRIGGER trg_contacts_touch ON contacts AFTER UPDATE AS SET NOCOUNT ON",
            "CREATE SEQUENCE invoice_seq",
            "ALTER TABLE sales ADD CONSTRAINT ck_sales_qty CHECK (qty > 0)",
            "CREATE TYPE phone_text FROM nvarchar(20)",
            "EXEC sp_addextendedproperty 'MS_Description', 'People we write to', 'SCHEMA', 'dbo', 'TABLE', 'contacts'",
            "EXEC sp_addextendedproperty 'MS_Description', 'Where invoices go', 'SCHEMA', 'dbo', 'TABLE', 'contacts', 'COLUMN', 'email'",
        ],
        BifrostDbProvider.PostgreSql =>
        [
            "CREATE VIEW kept_notes AS SELECT id, body FROM notes WHERE deleted_at IS NULL",
            "CREATE INDEX ix_contacts_email ON contacts (email)",
            "CREATE PROCEDURE refresh_contacts() LANGUAGE sql AS $$ UPDATE contacts SET email = email WHERE id = 0 $$",
            "CREATE FUNCTION contact_count() RETURNS bigint LANGUAGE sql AS $$ SELECT count(*) FROM contacts $$",
            "CREATE FUNCTION contacts_touch() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$",
            "CREATE TRIGGER trg_contacts_touch BEFORE UPDATE ON contacts FOR EACH ROW EXECUTE FUNCTION contacts_touch()",
            "CREATE SEQUENCE invoice_seq",
            "ALTER TABLE sales ADD CONSTRAINT ck_sales_qty CHECK (qty > 0)",
            "CREATE TYPE phone_text AS ENUM ('home', 'work')",
            "COMMENT ON TABLE contacts IS 'People we write to'",
            "COMMENT ON COLUMN contacts.email IS 'Where invoices go'",
        ],
        BifrostDbProvider.MySql =>
        [
            "CREATE VIEW kept_notes AS SELECT id, body FROM notes WHERE deleted_at IS NULL",
            "CREATE INDEX ix_contacts_email ON contacts (email)",
            "CREATE PROCEDURE refresh_contacts() UPDATE contacts SET email = email WHERE id = 0",
            "CREATE FUNCTION contact_count() RETURNS int READS SQL DATA RETURN (SELECT COUNT(*) FROM contacts)",
            "CREATE TRIGGER trg_contacts_touch BEFORE UPDATE ON contacts FOR EACH ROW SET NEW.email = NEW.email",
            "ALTER TABLE sales ADD CONSTRAINT ck_sales_qty CHECK (qty > 0)",
            "ALTER TABLE contacts COMMENT = 'People we write to'",
            "ALTER TABLE contacts MODIFY email varchar(100) NULL COMMENT 'Where invoices go'",
        ],
        _ =>
        [
            "CREATE VIEW kept_notes AS SELECT id, body FROM notes WHERE deleted_at IS NULL",
            "CREATE INDEX ix_contacts_email ON contacts (email)",
            "CREATE TRIGGER trg_contacts_touch AFTER UPDATE ON contacts BEGIN SELECT 1; END",
        ],
    };

    /// <summary>The kinds each engine has an object of after <see cref="ObjectsSql"/>.</summary>
    private static IReadOnlyList<string> KindsOn(BifrostDbProvider engine) => engine switch
    {
        BifrostDbProvider.MySql => ["schema", "table", "view", "column", "index", "constraint", "procedure", "function", "trigger"],
        BifrostDbProvider.Sqlite => ["schema", "table", "view", "column", "index", "constraint", "trigger"],
        _ => ["schema", "table", "view", "column", "index", "constraint", "procedure", "function", "trigger", "sequence", "type"],
    };

    private sealed record Fixture(DbaTestDb Db, IDbModel Model, DbaSession Session) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static async Task<Fixture> SeededAsync(BifrostDbProvider engine, string purpose)
    {
        Skip.IfNot(DbaTestDb.IsConfigured(engine), DbaTestDb.IsConfigured(engine) ? null : DbaTestDb.NotConfiguredReason(engine));
        var db = await DbaTestDb.CreateAsync(engine, purpose);
        await DataToolsSeed.SeedAsync(db);
        foreach (var sql in ObjectsSql(engine))
            await db.ExecuteAsync(sql);
        return new Fixture(db, await DataToolsSeed.ModelAsync(db), await db.SessionAsync());
    }

    private static DbaSearchRequest Request(params DbaSearchClause[] clauses) => new(
        clauses, new HashSet<string>(), new HashSet<string>(), [], [], [], [], [], [], true, true, DbaSearchRequest.MaxLimit);

    private static DbaSearchClause Term(string text, string field = "any", string mode = "contains") =>
        new(false, [new DbaSearchAtom(field, text, mode)]);

    private static Task<DbaSection<DbaSearchResult>> RunAsync(Fixture f, DbaSearchRequest r, DbaSearchGate? gate = null) =>
        f.Session.Provider.Search.SearchAsync(f.Session, f.Model, r, gate ?? new DbaSearchGate(), CancellationToken.None);

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Every_object_kind_is_listed_and_found_by_its_operator(BifrostDbProvider engine)
    {
        await using var f = await SeededAsync(engine, "search-kinds");
        var schema = DataToolsSeed.Schema(f.Db);

        foreach (var kind in KindsOn(engine))
        {
            var listed = await RunAsync(f, Request() with { Kinds = new HashSet<string> { kind }, Content = false });
            listed.Data!.Hits.Should().NotBeEmpty($"{engine} has a {kind}").And.OnlyContain(h => h.Kind == kind);
        }

        async Task<List<DbaSearchHit>> Find(string field, string text, string mode = "contains") =>
            [.. (await RunAsync(f, Request(Term(text, field, mode)) with { Content = false })).Data!.Hits];

        (await Find("schema", schema)).Should().Contain(h => h.Kind == "schema" && h.Name == schema);
        (await Find("table", "contacts")).Should().ContainSingle().Which.Should().Match<DbaSearchHit>(h =>
            h.Kind == "table" && h.Schema == schema && h.GraphQlTable != null);
        (await Find("view", "kept")).Should().ContainSingle(h => h.Name == "kept_notes")
            .Which.Definition.Should().Contain("deleted_at");
        (await Find("column", "contact_email")).Should().HaveCount(DataToolsSeed.GeneratedTables / DataToolsSeed.EmailEvery)
            .And.OnlyContain(h => h.Kind == "column" && h.Family == "text");
        (await Find("index", "ix_contacts")).Should().ContainSingle(h => h.Kind == "index" && h.Table == "contacts");
        (await Find("trigger", "touch")).Should().ContainSingle(h => h.Kind == "trigger" && h.Name == "trg_contacts_touch");
        // The base fixture's orders.customer_id REFERENCES customers: fk: matches the referenced table.
        (await Find("fk", "customers")).Should().Contain(h => h.Kind == "constraint" && h.SubKind == "foreign-key" && h.Table == "orders");
        // A column's detail line is what the column search showed besides its type: where its key points.
        (await Find("column", "customer_id")).Should().Contain(h => h.Table == "orders" && h.Detail == "→ customers.id" && h.DataType != null);
        (await Find("column", "id", "exact")).Should().Contain(h => h.Table == "contacts" && h.SubKind == "key");

        if (engine != BifrostDbProvider.Sqlite)
        {
            (await Find("constraint", "ck_sales")).Should().ContainSingle(h => h.SubKind == "check" && h.Table == "sales");
            (await Find("procedure", "refresh")).Should().ContainSingle(h => h.Name == "refresh_contacts");
            (await Find("function", "contact_count")).Should().ContainSingle(h => h.Kind == "function");
        }
        if (engine is BifrostDbProvider.SqlServer or BifrostDbProvider.PostgreSql)
        {
            (await Find("sequence", "invoice")).Should().ContainSingle(h => h.Name == "invoice_seq");
            (await Find("any", "phone_text")).Should().ContainSingle(h => h.Kind == "type");
        }
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task A_word_finds_definitions_and_comments_and_says_where(BifrostDbProvider engine)
    {
        await using var f = await SeededAsync(engine, "search-text");
        var hits = (await RunAsync(f, Request(Term("deleted_at")) with { Content = false })).Data!.Hits;
        hits.Should().Contain(h => h.Kind == "view" && h.Name == "kept_notes" && h.MatchedIn == "definition" && h.Snippet!.Contains("deleted_at"));
        hits.Should().Contain(h => h.Kind == "column" && h.Table == "notes" && h.MatchedIn == "name");

        if (engine != BifrostDbProvider.Sqlite)
        {
            (await RunAsync(f, Request(Term("email = email")) with { Content = false })).Data!.Hits
                .Should().Contain(h => h.Kind == "procedure" && h.MatchedIn == "definition");
            (await RunAsync(f, Request(Term("people we write")) with { Content = false })).Data!.Hits
                .Should().ContainSingle().Which.Should().Match<DbaSearchHit>(h => h.Kind == "table" && h.Name == "contacts" && h.MatchedIn == "comment");
            (await RunAsync(f, Request(Term("invoices go")) with { Content = false })).Data!.Hits
                .Should().ContainSingle().Which.Should().Match<DbaSearchHit>(h => h.Kind == "column" && h.Name == "email" && h.MatchedIn == "comment");
        }
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Content_hits_carry_the_row_key_the_column_and_facets_count_them(BifrostDbProvider engine)
    {
        await using var f = await SeededAsync(engine, "search-content");
        var result = (await RunAsync(f, Request(Term(DataToolsSeed.DuplicateEmail)))).Data!;
        result.Content.State.Should().Be("searched");
        result.Content.DatabaseBytes.Should().BePositive("the gate measured the database through the Space read");
        var hits = result.Content.Hits;
        hits.Should().HaveCount(2).And.OnlyContain(h => h.Table == "contacts" && h.Column == "email" && h.GraphQlTable == "contacts");
        hits.Select(h => h.KeyText).Should().BeEquivalentTo(["2", "4"]);
        hits.Should().OnlyContain(h => h.Key.Count == 1 && h.Key[0].Column == "id" && h.Key[0].GraphQlColumn == "id");
        result.Facets.Kinds.Should().Contain(new DbaSearchFacet("content", 2));

        // The view kept_notes repeats notes' rows: only the table is read, unless in: names the view.
        var viaTable = (await RunAsync(f, Request(Term("kept too", "content")))).Data!.Content.Hits;
        viaTable.Should().ContainSingle().Which.Table.Should().Be("notes");
        (await RunAsync(f, Request(Term("kept too", "content")) with { Tables = ["kept_notes"] })).Data!.Content.Hits
            .Should().ContainSingle().Which.Table.Should().Be("kept_notes");

        // A number compares with number columns: sales.product_id = 17 twice.
        var number = (await RunAsync(f, Request(Term(DataToolsSeed.OrphanProductId.ToString(System.Globalization.CultureInfo.InvariantCulture))))).Data!.Content;
        // The number is also compared with the integer key, which the statement selects twice:
        // under one output name SQL Server refused ORDER BY [id] as ambiguous in every table.
        number.TimedOut.Should().BeFalse();
        number.Tables.Should().NotContain(t => t.Note != null, "every table answers a number term");
        number.TablesSearched.Should().Be(number.TablesTotal);
        number.Hits.Should().Contain(h => h.Table == "sales" && h.Column == "product_id").And.HaveCountGreaterThanOrEqualTo(2);

        // A negated word leaves rows that have it out; content:-only terms skip the schema objects.
        var kept = (await RunAsync(f, Request(Term("example.com", "content"), new DbaSearchClause(true, [new DbaSearchAtom("any", "dup", "contains")]))
            with { Tables = ["contacts"] })).Data!;
        kept.Hits.Should().BeEmpty("a content: term matches no schema object");
        kept.Content.Hits.Select(h => h.KeyText).Should().BeEquivalentTo(["1", "3"]);
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Content_leaves_hidden_columns_out_unless_asked_and_caps_rows_per_table(BifrostDbProvider engine)
    {
        await using var f = await SeededAsync(engine, "search-hidden");
        // notes.secret is hidden by the fixture's rules; "s1" is only in it.
        (await RunAsync(f, Request(Term("s1", "content")) with { IncludeHidden = false })).Data!.Content.Hits.Should().BeEmpty();
        (await RunAsync(f, Request(Term("s1", "content")))).Data!.Content.Hits
            .Should().ContainSingle(h => h.Table == "notes" && h.Column == "secret");

        var capped = (await RunAsync(f, Request(Term("example.com", "content")) with { Tables = ["contacts"] },
            new DbaSearchGate(new DbaSearchOptions { ContentRowsPerTable = 1 }))).Data!.Content;
        capped.Hits.Should().ContainSingle().Which.KeyText.Should().Be("1", "the window is ordered by the key");
        capped.Tables.Should().ContainSingle(t => t.Table == "contacts" && t.More && t.Hits == 1);
        var whole = (await RunAsync(f, Request(Term("example.com", "content")) with { Tables = ["contacts"] })).Data!.Content;
        whole.Hits.Should().HaveCount(4, "the control: four contacts have the word, so the cap of 1 is what cut them");
        whole.Tables.Should().ContainSingle(t => t.Table == "contacts" && !t.More);
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task Content_is_off_over_the_size_limit_unless_in_names_the_tables(BifrostDbProvider engine)
    {
        await using var f = await SeededAsync(engine, "search-gate");
        var small = new DbaSearchGate(new DbaSearchOptions { ContentSizeLimitBytes = 1 });

        var off = (await RunAsync(f, Request(Term(DataToolsSeed.DuplicateEmail)), small)).Data!;
        off.Content.State.Should().Be("too-large");
        off.Content.Hits.Should().BeEmpty();
        off.Content.LimitBytes.Should().Be(1);
        off.Content.Reason.Should().StartWith("Content search is off: ").And.Contain("is over the 1 B limit");
        off.Hits.Should().BeEmpty("the schema search still ran; nothing is named dup@example.com");

        var named = (await RunAsync(f, Request(Term(DataToolsSeed.DuplicateEmail)) with { Tables = ["contacts"] }, small)).Data!.Content;
        named.State.Should().Be("searched");
        named.Hits.Should().HaveCount(2);
        named.TablesTotal.Should().Be(1);

        (await RunAsync(f, Request(Term(DataToolsSeed.DuplicateEmail)) with { Content = false })).Data!.Content.State.Should().Be("off");
        (await RunAsync(f, Request(Term("contacts", "table")))).Data!.Content.State.Should().Be("no-terms");
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task A_spent_time_budget_stops_the_content_search_and_says_so(BifrostDbProvider engine)
    {
        await using var f = await SeededAsync(engine, "search-budget");
        var spent = new DbaSearchGate(new DbaSearchOptions { ContentBudget = TimeSpan.Zero });
        var content = (await RunAsync(f, Request(Term(DataToolsSeed.DuplicateEmail)), spent)).Data!.Content;
        content.TimedOut.Should().BeTrue();
        content.Hits.Should().BeEmpty();
        content.TablesSearched.Should().Be(0);
        content.TablesTotal.Should().BePositive("the control: there were tables left to search");
    }

    /// <summary>
    /// A clock that moves one second each time the budget is read, and whose timers never fire:
    /// the budget runs out after a fixed number of tables whatever the machine's speed.
    /// </summary>
    private sealed class SteppingClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Add(ref _ticks, TimeSpan.TicksPerSecond) - TimeSpan.TicksPerSecond;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new Never();

        private sealed class Never : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [SkippableTheory]
    [MemberData(nameof(DbaTestDb.Engines), MemberType = typeof(DbaTestDb))]
    public async Task A_budget_spent_partway_keeps_the_rows_read_and_reads_no_further_table(BifrostDbProvider engine)
    {
        await using var f = await SeededAsync(engine, "search-budget-partway");
        // Four tables hold an "o" in a text column, read in name order: contacts, notes, products,
        // tenant_docs (sales has no text column). The clock reads 0 at the start and one second
        // more before each table: 1 and 2 are inside 2.5 s, 3 is past it.
        var request = Request(Term("o", "content")) with { Tables = ["contacts", "notes", "products", "sales", "tenant_docs"] };
        var partway = new DbaSearchGate(new DbaSearchOptions { ContentBudget = TimeSpan.FromSeconds(2.5), Clock = new SteppingClock() });

        var content = (await RunAsync(f, request, partway)).Data!.Content;
        content.State.Should().Be("searched");
        content.TimedOut.Should().BeTrue();
        content.TablesSearched.Should().Be(2);
        content.TablesTotal.Should().Be(4);
        content.Hits.Select(h => h.Table).Distinct().Should().BeEquivalentTo(["contacts", "notes"]);

        // Control: with the whole budget the later tables do have matching rows.
        var whole = (await RunAsync(f, request, new DbaSearchGate(new DbaSearchOptions { Clock = new SteppingClock() }))).Data!.Content;
        whole.TimedOut.Should().BeFalse();
        whole.TablesSearched.Should().Be(4);
        whole.Hits.Select(h => h.Table).Distinct().Should().BeEquivalentTo(["contacts", "notes", "products", "tenant_docs"]);
    }
}
