using BifrostQL.Core.Model;
using BifrostQL.Dba.Advisor;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;
using FluentAssertions;
using Xunit;
using static BifrostQL.Dba.Test.Advisor.AdvisorTables;

namespace BifrostQL.Dba.Test.Advisor;

public sealed class CoveringAdvisorTests
{
    private static readonly IndexEngineRules SqlServer = IndexEngineRules.For(BifrostDbProvider.SqlServer);
    private static readonly IndexEngineRules MySql = IndexEngineRules.For(BifrostDbProvider.MySql);

    [Fact]
    public void A_family_gets_its_equality_key_its_sort_and_the_rest_as_include()
    {
        var orders = Orders();
        var p = Read(orders, ["customer_id"], ["total", "id"], order: [new DbaIndexKeyColumn("created_at", true)]);

        var c = CoveringAdvisor.Candidate(p, SqlServer, out var served)!;

        served.Should().BeFalse();
        c.Keys.Should().Equal(new DbaIndexKeyColumn("customer_id", false), new DbaIndexKeyColumn("created_at", true));
        c.EqualityCount.Should().Be(1);
        // id is the clustered key: every nonclustered entry carries it already.
        c.Includes.Should().Equal("total");
        c.KeyOnly.Should().BeFalse();
    }

    [Fact]
    public void Equality_columns_are_ordered_most_selective_first()
    {
        var c = CoveringAdvisor.Candidate(Read(Orders(), ["status", "customer_id"], ["total"]), SqlServer, out _)!;
        c.Keys.Select(k => k.Column).Should().Equal("customer_id", "status");
    }

    [Fact]
    public void A_range_column_follows_the_equality_prefix_and_a_different_sort_does_not()
    {
        var c = CoveringAdvisor.Candidate(
            Read(Orders(), ["customer_id"], ["total"], range: ["created_at"], order: [new DbaIndexKeyColumn("status", false)]), SqlServer, out _)!;
        c.Keys.Select(k => k.Column).Should().Equal("customer_id", "created_at");
        c.Includes.Should().Equal("status", "total");
    }

    [Fact]
    public void A_table_kept_in_the_order_a_statement_asks_for_needs_no_index_for_its_sort()
    {
        // ORDER BY the clustered key: the table is read in that order, without a sort.
        var c = CoveringAdvisor.Candidate(
            Read(Orders(), [], ["id", "total"], order: [new DbaIndexKeyColumn("id", false)]), SqlServer, out var served);
        c.Should().BeNull();
        served.Should().BeTrue();
    }

    [Fact]
    public void A_sort_the_table_is_not_kept_in_still_gets_an_index()
    {
        // Control for the test above: the clustered key is id, so this statement does sort.
        var c = CoveringAdvisor.Candidate(
            Read(Orders(), [], ["id", "total"], order: [new DbaIndexKeyColumn("created_at", false)]), SqlServer, out var served)!;
        served.Should().BeFalse();
        c.Keys.Select(k => k.Column).Should().Equal("created_at");
    }

    [Fact]
    public void An_existing_covering_index_already_serves_the_family()
    {
        var orders = Orders(BifrostDbProvider.SqlServer, Index("ix_cust_total", 5, ["customer_id"], ["total"]));
        var c = CoveringAdvisor.Candidate(Read(orders, ["customer_id"], ["total"]), SqlServer, out var served);
        c.Should().BeNull();
        served.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, 20_000.0)]
    public void What_the_engine_measured_overrules_an_index_the_model_thinks_serves_the_family(bool noIndexUsed, double? rowsExamined)
    {
        // Control: by the model, (customer_id) INCLUDE (total) serves this family.
        var orders = Orders(BifrostDbProvider.MySql, Index("ix_cust_total", 5, ["customer_id", "total"]));
        var modelled = Read(orders, ["customer_id"], ["total"]);
        CoveringAdvisor.Candidate(modelled, MySql, out var servedByModel).Should().BeNull();
        servedByModel.Should().BeTrue();

        // MySQL's statement history says it ran with no index, or read the whole table.
        var measured = modelled with { NoIndexUsed = noIndexUsed, RowsExaminedPerRun = rowsExamined };
        var c = CoveringAdvisor.Candidate(measured, MySql, out var served);

        served.Should().BeFalse();
        c.Should().NotBeNull();
        c!.Keys[0].Column.Should().Be("customer_id");
        c.Rationale.Should().Contain(r => r.StartsWith("The engine", StringComparison.Ordinal));
    }

    [Fact]
    public void Extended_keys_drop_the_trailing_primary_key_on_innodb()
    {
        var c = CoveringAdvisor.Candidate(Read(Orders(BifrostDbProvider.MySql), ["customer_id"], ["total"], order: [new DbaIndexKeyColumn("id", false)]), MySql, out _)!;
        c.Keys.Select(k => k.Column).Should().Equal("customer_id");
        c.Includes.Should().Equal("total");
    }

    [Fact]
    public void A_column_the_engine_cannot_index_is_left_out_with_a_reason_and_the_index_is_key_only()
    {
        var orders = Orders(BifrostDbProvider.MySql);
        orders = orders with { Columns = [.. orders.Columns, new AdvisorColumn("notes", 6, "text", 500, null, null, false, false)] };
        var c = CoveringAdvisor.Candidate(Read(orders, ["customer_id"], ["total", "notes"]), MySql, out _)!;
        c.Includes.Should().Equal("total");
        c.KeyOnly.Should().BeTrue();
        c.Rationale.Should().Contain(r => r.Contains("notes"));
    }

    [Fact]
    public void A_lob_column_is_never_a_key_column_on_sql_server()
    {
        var orders = Orders();
        orders = orders with { Columns = [.. orders.Columns, new AdvisorColumn("body", 6, "nvarchar", 500, null, null, false, true)] };
        var c = CoveringAdvisor.Candidate(Read(orders, ["body", "customer_id"], ["total"]), SqlServer, out _)!;
        c.Keys.Select(k => k.Column).Should().Equal("customer_id");
        c.Includes.Should().Contain("body");
    }

    [Fact]
    public void The_key_is_cut_to_the_engine_byte_limit()
    {
        var orders = Orders();
        orders = orders with
        {
            Columns = [.. orders.Columns, new AdvisorColumn("a", 6, "nvarchar", 100, 1000, 10_000), new AdvisorColumn("b", 7, "nvarchar", 100, 1000, 9_000)],
        };
        var c = CoveringAdvisor.Candidate(Read(orders, ["a", "b"], ["total"]), SqlServer, out _)!;
        c.Keys.Sum(k => orders.Column(k.Column)!.MaxBytes).Should().BeLessThanOrEqualTo(1700);
        c.Keys.Select(k => k.Column).Should().Equal("a");
        c.Rationale.Should().Contain(r => r.Contains("1700"));
    }

    [Fact]
    public void Select_star_on_a_wide_row_gives_a_key_only_index_not_a_copy_of_the_table()
    {
        var orders = Orders();
        orders = orders with { Columns = [.. orders.Columns, new AdvisorColumn("note", 6, "nvarchar", 200, 800, null)] };
        var c = CoveringAdvisor.Candidate(Read(orders, ["customer_id"], [], selectsAll: true), SqlServer, out _)!;
        c.Includes.Should().BeEmpty();
        c.KeyOnly.Should().BeTrue();
    }

    [Fact]
    public void Consolidation_merges_a_family_whose_key_is_a_prefix_into_one_covering_index()
    {
        var orders = Orders();
        var byCustomer = CoveringAdvisor.Candidate(Read(orders, ["customer_id"], ["total"], fingerprint: "a"), SqlServer, out _)!;
        var byCustomerSorted = CoveringAdvisor.Candidate(
            Read(orders, ["customer_id"], ["status"], order: [new DbaIndexKeyColumn("created_at", false)], fingerprint: "b"), SqlServer, out _)!;

        var set = CoveringAdvisor.Consolidate([byCustomer, byCustomerSorted], SqlServer, readMostly: true, tableWrites: 0, []);

        var merged = set.Should().ContainSingle().Subject;
        merged.Keys.Select(k => k.Column).Should().Equal("customer_id", "created_at");
        merged.Includes.Should().BeEquivalentTo(["status", "total"]);
        merged.Patterns.Select(p => p.Fingerprint).Should().BeEquivalentTo(["a", "b"]);
    }

    [Fact]
    public void Shared_equality_columns_lead_so_two_families_share_one_index()
    {
        var orders = Orders();
        // (status, customer_id) and (customer_id): ranked by how many families use each column, the
        // shared customer_id leads, and the shorter family's key becomes a prefix.
        var both = CoveringAdvisor.Candidate(Read(orders, ["status", "customer_id"], ["total"], fingerprint: "a"), SqlServer, out _)!;
        var one = CoveringAdvisor.Candidate(Read(orders, ["customer_id"], ["created_at"], fingerprint: "b"), SqlServer, out _)!;

        var set = CoveringAdvisor.Consolidate([both, one], SqlServer, readMostly: true, tableWrites: 0, []);

        set.Should().ContainSingle().Which.Keys.Select(k => k.Column).Should().Equal("customer_id", "status");
    }

    [Fact]
    public void Read_mostly_keeps_several_covering_indexes_where_the_write_weighted_set_keeps_one()
    {
        var orders = Orders();
        var hot = CoveringAdvisor.Candidate(Read(orders, ["customer_id"], ["total"], executions: 100, fingerprint: "hot"), SqlServer, out _)!;
        var cold = CoveringAdvisor.Candidate(Read(orders, [], ["total"], executions: 10, range: ["created_at"], fingerprint: "cold"), SqlServer, out _)!;
        const double writes = 2000;

        var readMostly = CoveringAdvisor.Consolidate([hot, cold], SqlServer, readMostly: true, writes, []);
        var notes = new List<string>();
        var weighted = CoveringAdvisor.Consolidate([hot, cold], SqlServer, readMostly: false, writes, notes);

        readMostly.Should().HaveCount(2);
        readMostly.Should().OnlyContain(c => c.Includes.Count > 0 && !c.KeyOnly);
        weighted.Should().ContainSingle().Which.Keys[0].Column.Should().Be("customer_id");
        notes.Should().ContainSingle(n => n.Contains("created_at") && n.Contains("more in writes"));
    }

    [Fact]
    public void Read_mostly_turns_on_under_one_percent_writes_or_on_a_read_only_connection()
    {
        var orders = Orders();
        var reads = Read(orders, ["customer_id"], ["total"], executions: 1000);

        CoveringAdvisor.ReadMostly(null, [reads, Write(orders, 5)], false).On.Should().BeTrue();
        CoveringAdvisor.ReadMostly(null, [reads, Write(orders, 50)], false).On.Should().BeFalse();
        CoveringAdvisor.ReadMostly(null, [reads, Write(orders, 50)], true).On.Should().BeTrue();
        CoveringAdvisor.ReadMostly(false, [reads], true).On.Should().BeFalse();
        CoveringAdvisor.ReadMostly(null, [reads, Write(orders, 50)], false).WriteShare.Should().BeApproximately(50 / 1050d, 1e-9);
    }

    [Fact]
    public void Finish_names_the_index_lists_what_it_supersedes_and_sums_the_trade_off()
    {
        var narrow = Index("ix_orders_customer", 5, ["customer_id"]);
        var orders = Orders(BifrostDbProvider.SqlServer, narrow, Index("ix_orders_status", 6, ["status"]));
        var pattern = Read(orders, ["customer_id"], ["total"], executions: 100);
        var candidate = CoveringAdvisor.Candidate(pattern, SqlServer, out _)!;

        var result = CoveringAdvisor.Finish(3, [candidate], [pattern, Write(orders, 1)], SqlServer, (true, "on", 0.01), 0, []);

        var s = result.Suggestions.Should().ContainSingle().Subject;
        s.IndexName.Should().Be("ix_orders_customer_id_cov");
        s.Supersedes.Should().Equal(narrow.Ref);
        result.DropCandidates.Should().ContainSingle(d => d.IndexName == "ix_orders_customer" && d.SupersededBy == s.IndexName && d.Reason == "superseded");
        s.ReadsSaved.Should().BeGreaterThan(0);
        s.ExtraWrites.Should().BeGreaterThan(0);
        s.Cost.EstSizeBytes.Should().BeGreaterThan(0).And.BeLessThan(20_000L * orders.RowBytes);
        s.Rationale.Should().Contain(r => r.StartsWith("Covering", StringComparison.Ordinal));
        result.Summary.StatementsServed.Should().Be(1);
        result.Summary.TotalSizeBytes.Should().Be(s.Cost.EstSizeBytes);
        result.Summary.ReadsSaved.Should().Be(s.ReadsSaved);
    }

    [Fact]
    public void A_unique_index_is_never_superseded()
    {
        var unique = Index("ux_orders_customer", 5, ["customer_id"]) with { Unique = true };
        var orders = Orders(BifrostDbProvider.SqlServer, unique);
        var pattern = Read(orders, ["customer_id"], ["total"]);
        var candidate = CoveringAdvisor.Candidate(pattern, SqlServer, out _)!;

        var result = CoveringAdvisor.Finish(2, [candidate], [pattern], SqlServer, (true, "on", null), 0, []);

        result.DropCandidates.Should().BeEmpty();
        result.Suggestions.Single().Supersedes.Should().BeEmpty();
    }

    [Fact]
    public void An_invalid_index_with_the_same_key_is_not_superseded_and_does_not_serve_the_family()
    {
        // A cancelled CREATE INDEX CONCURRENTLY leaves the very index the advisor suggests, INVALID:
        // it must stay listable as "invalid", not be filed as "superseded" by its own replacement.
        var invalid = Index("ix_orders_customer_id_cov", 5, ["customer_id"], ["total"]) with { Invalid = true };
        var orders = Orders(BifrostDbProvider.PostgreSql, invalid);
        var pattern = Read(orders, ["customer_id"], ["total"]);
        var candidate = CoveringAdvisor.Candidate(pattern, IndexEngineRules.For(BifrostDbProvider.PostgreSql), out var served);
        served.Should().BeFalse();

        var result = CoveringAdvisor.Finish(2, [candidate!], [pattern], IndexEngineRules.For(BifrostDbProvider.PostgreSql), (true, "on", null), 0, []);

        result.DropCandidates.Should().BeEmpty();
        result.Suggestions.Single().Supersedes.Should().BeEmpty();
    }

    [Fact]
    public void The_suggestion_id_is_stable_for_the_same_index()
    {
        var orders = Orders();
        var a = CoveringAdvisor.Candidate(Read(orders, ["customer_id"], ["total"], fingerprint: "a"), SqlServer, out _)!;
        var b = CoveringAdvisor.Candidate(Read(orders, ["customer_id"], ["total"], fingerprint: "b", executions: 7), SqlServer, out _)!;
        var other = CoveringAdvisor.Candidate(Read(orders, ["customer_id"], ["status"]), SqlServer, out _)!;

        CoveringAdvisor.SuggestionId(orders, a).Should().Be(CoveringAdvisor.SuggestionId(orders, b));
        CoveringAdvisor.SuggestionId(orders, a).Should().NotBe(CoveringAdvisor.SuggestionId(orders, other));
    }

    [Fact]
    public void Two_alternative_indexes_for_the_same_statements_become_one_and_their_saving_counts_once()
    {
        // H-01: Severity = 3 AND LoggedAt > ? AND Payload LIKE 'xx%'. The statement's own pattern
        // and the engine's pattern list the two ranges in different orders, so one candidate keys
        // (customer_id, created_at) and the other (customer_id, total). Each serves both.
        var orders = Orders();
        var statement = Read(orders, ["customer_id"], ["status"], executions: 6, range: ["created_at", "total"], fingerprint: "stmt");
        var engine = Read(orders, ["customer_id"], ["status"], executions: 6, range: ["total", "created_at"], fingerprint: "mi:customer_id@orders");
        var byDate = CoveringAdvisor.Candidate(statement, SqlServer, out _)!;
        var byTotal = CoveringAdvisor.Candidate(engine, SqlServer, out _)!;
        byDate.Keys.Select(k => k.Column).Should().Equal("customer_id", "created_at");
        byTotal.Keys.Select(k => k.Column).Should().Equal("customer_id", "total");

        var notes = new List<string>();
        var set = CoveringAdvisor.Consolidate([byDate, byTotal], SqlServer, readMostly: true, tableWrites: 0, notes);
        var result = CoveringAdvisor.Finish(3, set, [statement, engine], SqlServer, (true, "on", null), 0, notes);

        var only = result.Suggestions.Should().ContainSingle().Subject;
        only.Benefit.Queries.Should().BeEquivalentTo(["stmt", "mi:customer_id@orders"]);
        // Each family's saving once: what the better index saves on it, not once per index.
        var once = new[] { statement, engine }.Sum(p =>
            (CoveringAdvisor.CurrentPages(p, SqlServer) - Math.Min(
                CoveringAdvisor.AccessPages(p, byDate.Keys, byDate.Includes.ToArray(), false, SqlServer),
                CoveringAdvisor.AccessPages(p, byTotal.Keys, byTotal.Includes.ToArray(), false, SqlServer))) * p.Executions);
        result.Summary.ReadsSaved.Should().BeApproximately(once, 0.1);
        result.Summary.TotalSizeBytes.Should().Be(only.Cost.EstSizeBytes);
        notes.Should().ContainSingle(n => n.Contains("already serves the same statements"));
    }

    [Fact]
    public void Two_indexes_that_serve_different_statements_are_both_kept()
    {
        // Control for the cover: disjoint families keep one index each.
        var orders = Orders();
        var byCustomer = CoveringAdvisor.Candidate(Read(orders, ["customer_id"], ["total"], fingerprint: "a"), SqlServer, out _)!;
        var byDate = CoveringAdvisor.Candidate(Read(orders, [], ["total"], range: ["created_at"], fingerprint: "b"), SqlServer, out _)!;

        var set = CoveringAdvisor.Consolidate([byCustomer, byDate], SqlServer, readMostly: true, tableWrites: 0, []);

        set.Should().HaveCount(2);
        set.Select(c => c.Patterns.Single().Fingerprint).Should().BeEquivalentTo(["a", "b"]);
    }

    [Fact]
    public void A_missing_index_entry_that_seeks_what_a_statement_seeks_folds_into_that_statement()
    {
        var orders = Orders();
        var statement = Read(orders, ["customer_id"], ["status"], executions: 6, range: ["created_at"], fingerprint: "stmt");
        var dmv = Read(orders, ["customer_id"], ["total"], executions: 6, range: ["created_at"], fingerprint: "mi:customer_id,created_at@orders") with { Basis = "engine", CostBefore = 2.5 };
        var unrelated = Read(orders, ["status"], [], executions: 3, fingerprint: "mi:status@orders") with { Basis = "engine" };

        var patterns = IndexAdvisorSource.FoldEngineAdvice([dmv, unrelated], [statement]);

        patterns.Select(p => p.Fingerprint).Should().BeEquivalentTo(["stmt", "mi:status@orders"]);
        var folded = patterns.Single(p => p.Fingerprint == "stmt");
        folded.Basis.Should().Be("engine");
        folded.CostBefore.Should().Be(2.5);
        folded.Referenced.Should().Contain(["status", "total"]);
        folded.Executions.Should().Be(6);
    }

    [Theory]
    [InlineData(DbaReasonCode.ExtensionMissing)]
    [InlineData(DbaReasonCode.Permission)]
    public void The_advisor_keeps_the_workload_s_real_reason_so_heading_and_sentence_agree(DbaReasonCode code)
    {
        // H-19: the heading came from "extension missing" while the sentence said "no workload".
        var why = new DbaUnavailable(code, "pg_stat_statements is not installed.", "CREATE EXTENSION pg_stat_statements;", DbaFeatures.TopQueries);

        var reason = IndexAdvisorSource.WorkloadReason(why, IndexAdvisorSource.NoInputSentence);

        reason.Code.Should().Be(code);
        reason.Sentence.Should().StartWith("pg_stat_statements is not installed.");
        reason.Remedy.Should().Be(why.Remedy);
        reason.Feature.Should().Be(DbaFeatures.Advisor);
    }

    [Fact]
    public void With_no_real_reason_the_advisor_says_not_applicable_with_its_own_sentence()
    {
        var reason = IndexAdvisorSource.WorkloadReason(DbaUnavailable.NotApplicable(DbaFeatures.TopQueries, "Choose a recording."), IndexAdvisorSource.FallbackSentence);
        reason.Code.Should().Be(DbaReasonCode.NotApplicable);
        reason.Sentence.Should().Be(IndexAdvisorSource.FallbackSentence);
        IndexAdvisorSource.WorkloadReason(null, IndexAdvisorSource.NoInputSentence).Code.Should().Be(DbaReasonCode.NotApplicable);
    }
}
