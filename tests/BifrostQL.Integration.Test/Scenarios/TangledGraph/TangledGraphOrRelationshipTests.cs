using FluentAssertions;
using static BifrostQL.Integration.Test.Scenarios.TangledGraph.TangledSeed;

namespace BifrostQL.Integration.Test.Scenarios.TangledGraph;

[Trait("Category", "Scenario")]
public sealed class SqlServerTangledOrRelationshipTests(SqlServerTangledReadFixture f) : TangledGraphOrRelationshipTests(f), IClassFixture<SqlServerTangledReadFixture>;
[Trait("Category", "Scenario")]
public sealed class PostgresTangledOrRelationshipTests(PostgresTangledReadFixture f) : TangledGraphOrRelationshipTests(f), IClassFixture<PostgresTangledReadFixture>;
[Trait("Category", "Scenario")]
public sealed class MySqlTangledOrRelationshipTests(MySqlTangledReadFixture f) : TangledGraphOrRelationshipTests(f), IClassFixture<MySqlTangledReadFixture>;
[Trait("Category", "Scenario")]
public sealed class SqliteTangledOrRelationshipTests(SqliteTangledReadFixture f) : TangledGraphOrRelationshipTests(f), IClassFixture<SqliteTangledReadFixture>;

/// <summary>
/// A to-one relationship filter under <c>or</c> (the table search "own columns OR the
/// parent's name") over GraphQL on each engine. The relationship branch renders as an
/// <c>fk IN (SELECT … FROM parent WHERE …)</c> predicate carrying the parent's tenant and
/// soft-delete scope, so a parent the caller cannot see never satisfies the branch. Every
/// answer is compared with a C# walk of <see cref="TangledSeed"/>.
/// </summary>
public abstract class TangledGraphOrRelationshipTests
{
    private readonly TangledReadFixture _fixture;

    protected TangledGraphOrRelationshipTests(TangledReadFixture fixture) => _fixture = fixture;

    private TangledHost Host
    {
        get
        {
            Skip.If(_fixture.Host is null, _fixture.SkipReason);
            return _fixture.Host!;
        }
    }

    private TangledSeed S => Host.Seed;
    private ScenarioEngine Engine => Host.Db.Engine;

    private async Task<List<int>> PostIdsAsync(string filter, string tenant)
    {
        var data = await Host.DataAsync($"{{ posts(filter: {filter}, sort: [id_asc], limit: -1) {{ data {{ id }} }} }}", tenant);
        return TangledAssert.Ids(data.GetProperty("posts"));
    }

    private User? UserVisibleTo(int id, string tenant) => S.Users.FirstOrDefault(u => u.Id == id && u.Tenant == tenant);
    private Post? PostVisibleTo(int? id, string tenant) => id is null ? null : S.Posts.FirstOrDefault(p => p.Id == id && Visible(p, tenant));

    [SkippableFact]
    public async Task Or_of_an_own_column_and_a_to_one_link_returns_the_union()
    {
        const string title = "école reply three";
        var ids = await PostIdsAsync(
            $"{{ or: [ {{ title: {{ _eq: \"{title}\" }} }}, {{ users: {{ handle: {{ _contains: \"zo\" }} }} }} ] }}", Acme);

        var byTitle = S.Posts.Where(p => Visible(p, Acme) && p.Title == title).Select(p => p.Id).ToList();
        var byAuthor = S.Posts.Where(p => Visible(p, Acme) && UserVisibleTo(p.AuthorId, Acme)?.Handle.Contains("zo", StringComparison.OrdinalIgnoreCase) == true).Select(p => p.Id).ToList();
        byTitle.Should().NotBeEmpty("control: the title branch matches on its own");
        byAuthor.Except(byTitle).Should().NotBeEmpty("control: the link branch adds rows the title branch does not");
        ids.Should().Equal(byTitle.Union(byAuthor).OrderBy(i => i), $"[{Engine}] the OR is a union, not the AND the join form gave");
    }

    [SkippableFact]
    public async Task A_parent_of_another_tenant_never_satisfies_the_or_branch()
    {
        // Zeta's post 31 replies to acme post 2. Zeta cannot see post 2, so "a reply to post 2"
        // must match nothing for zeta, even ORed with a branch that matches nothing either.
        const string replyTo2 = "{ or: [ { title: { _eq: \"no such title\" } }, { posts: { id: { _eq: 2 } } } ] }";
        (await PostIdsAsync(replyTo2, Zeta)).Should().BeEmpty(
            $"[{Engine}] the parent sub-query carries the parent's tenant scope");

        // Controls: the same filter finds acme's replies to post 2 for acme, and for zeta it
        // finds replies to a zeta parent, so the branch itself works for both tenants.
        var acmeReplies = S.Posts.Where(p => Visible(p, Acme) && p.ReplyToId == 2).Select(p => p.Id).OrderBy(i => i).ToList();
        acmeReplies.Should().NotBeEmpty();
        (await PostIdsAsync(replyTo2, Acme)).Should().Equal(acmeReplies);
        var zetaReplies = S.Posts.Where(p => Visible(p, Zeta) && p.ReplyToId == 30).Select(p => p.Id).OrderBy(i => i).ToList();
        zetaReplies.Should().NotBeEmpty();
        (await PostIdsAsync("{ or: [ { title: { _eq: \"no such title\" } }, { posts: { id: { _eq: 30 } } } ] }", Zeta))
            .Should().Equal(zetaReplies);
        S.Posts.Single(p => p.Id == 31).Should().Match<Post>(p => p.Tenant == Zeta && p.ReplyToId == 2,
            "fixture: a zeta row whose parent is acme's");
    }

    [SkippableFact]
    public async Task A_soft_deleted_parent_never_satisfies_the_or_branch()
    {
        var deleted = S.Posts.Single(p => p.DeletedAt is not null && p.Tenant == Acme && p.Id == 6);
        var children = S.Posts.Where(p => p.ReplyToId == deleted.Id && Visible(p, Acme)).ToList();
        children.Should().NotBeEmpty("fixture: the soft-deleted post has visible replies");

        var ids = await PostIdsAsync(
            $"{{ or: [ {{ title: {{ _eq: \"no such title\" }} }}, {{ posts: {{ title: {{ _eq: \"{deleted.Title}\" }} }} }} ] }}", Acme);

        ids.Should().BeEmpty($"[{Engine}] the parent sub-query carries the parent's soft-delete scope");
    }

    [SkippableFact]
    public async Task And_of_an_or_with_a_link_and_a_second_link_matches_the_seed()
    {
        // and: [ { or: [own, users] }, posts ] — the OR's link is a predicate, the AND's a join.
        var ids = await PostIdsAsync(
            "{ and: [ { or: [ { title: { _eq: \"Root post zero 🌱\" } }, { users: { handle: { _eq: \"zoe\" } } } ] }, { posts: { seq: { _lt: 12 } } } ] }",
            Acme);

        var expected = S.Posts
            .Where(p => Visible(p, Acme))
            .Where(p => p.Title == "Root post zero 🌱" || UserVisibleTo(p.AuthorId, Acme)?.Handle == "zoe")
            .Where(p => PostVisibleTo(p.ReplyToId, Acme) is { Seq: < 12 })
            .Select(p => p.Id).OrderBy(i => i).ToList();
        expected.Should().NotBeEmpty("control: the combination matches rows");
        ids.Should().Equal(expected, $"[{Engine}] nested AND/OR over two links");
    }

    [SkippableFact]
    public async Task Or_of_an_and_holding_a_link_matches_the_seed()
    {
        // or: [ { and: [own, users] }, own2 ] — the link sits two levels under the OR.
        var ids = await PostIdsAsync(
            "{ or: [ { and: [ { seq: { _gt: 2 } }, { users: { handle: { _eq: \"zoe\" } } } ] }, { id: { _eq: 0 } } ] }", Acme);

        var expected = S.Posts
            .Where(p => Visible(p, Acme))
            .Where(p => (p.Seq > 2 && UserVisibleTo(p.AuthorId, Acme)?.Handle == "zoe") || p.Id == 0)
            .Select(p => p.Id).OrderBy(i => i).ToList();
        expected.Count.Should().BeGreaterThan(1);
        ids.Should().Equal(expected, $"[{Engine}] a link inside an AND inside an OR");
    }

    [SkippableFact]
    public async Task Or_over_a_two_hop_link_matches_the_seed()
    {
        // team_members → teams → orgs, ORed with an own column.
        const string org = "منظمة أكمي";
        var data = await Host.DataAsync(
            $"{{ team_members(filter: {{ or: [ {{ role: {{ _eq: \"lead\" }} }}, {{ teams: {{ orgs: {{ name: {{ _eq: \"{org}\" }} }} }} }} ] }}, sort: [id_asc], limit: -1) {{ data {{ id }} }} }}",
            Acme);

        var orgId = S.Orgs.Single(o => o.Name == org).Id;
        var expected = S.Members
            .Where(m => m.Tenant == Acme)
            .Where(m => m.Role == "lead" || S.Teams.Any(t => t.Id == m.TeamId && t.Tenant == Acme && t.OrgId == orgId))
            .Select(m => m.Id).OrderBy(i => i).ToList();
        var leads = S.Members.Where(m => m.Tenant == Acme && m.Role == "lead").Select(m => m.Id).ToList();
        leads.Should().NotBeEmpty("control: the own-column branch matches on its own");
        expected.Except(leads).Should().NotBeEmpty("control: the two-hop branch adds non-lead members");
        TangledAssert.Ids(data.GetProperty("team_members")).Should().Equal(expected, $"[{Engine}] OR over a two-hop link");
    }

    [SkippableFact]
    public async Task Or_over_a_composite_key_link_is_refused_with_a_clear_error()
    {
        var reply = await Host.GqlAsync(
            "{ reactions(filter: { or: [ { kind: { _eq: \"x\" } }, { commits: { seq: { _eq: 1 } } } ] }) { data { id } } }", Acme);

        reply.TryGetProperty("errors", out var errors).Should().BeTrue($"[{Engine}] {reply.GetRawText()}");
        errors[0].GetProperty("message").GetString().Should().Contain("composite", $"[{Engine}] the refusal names the cause");
    }

    [SkippableFact]
    public async Task Or_over_a_to_many_link_is_refused_by_the_filter_schema()
    {
        // users → posts is one-to-many: the filter input has no field for it, so the request
        // is refused before any SQL.
        var reply = await Host.GqlAsync(
            "{ users(filter: { or: [ { handle: { _eq: \"zoe\" } }, { posts: { title: { _eq: \"x\" } } } ] }) { data { id } } }", Acme);

        reply.TryGetProperty("errors", out var errors).Should().BeTrue($"[{Engine}] {reply.GetRawText()}");
        errors[0].GetProperty("message").GetString().Should().Contain("posts");
    }
}
