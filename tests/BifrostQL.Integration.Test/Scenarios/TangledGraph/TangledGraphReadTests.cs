using System.Text.Json;
using FluentAssertions;
using static BifrostQL.Integration.Test.Scenarios.TangledGraph.TangledSeed;

namespace BifrostQL.Integration.Test.Scenarios.TangledGraph;

/// <summary>One seeded database and host per engine, shared by the read-only facts of a class.</summary>
public abstract class TangledReadFixture : IAsyncLifetime
{
    protected abstract ScenarioEngine Engine { get; }

    public TangledHost? Host { get; private set; }

    public string? SkipReason { get; private set; }

    public async Task InitializeAsync()
    {
        if (!TangledDb.IsAvailable(Engine))
        {
            SkipReason = TangledDb.NotAvailableReason(Engine);
            return;
        }
        Host = await TangledHost.StartAsync(Engine, "tangled graph reads");
    }

    public async Task DisposeAsync()
    {
        if (Host is not null)
            await Host.DisposeAsync();
    }
}

public sealed class SqlServerTangledReadFixture : TangledReadFixture { protected override ScenarioEngine Engine => ScenarioEngine.SqlServer; }
public sealed class PostgresTangledReadFixture : TangledReadFixture { protected override ScenarioEngine Engine => ScenarioEngine.Postgres; }
public sealed class MySqlTangledReadFixture : TangledReadFixture { protected override ScenarioEngine Engine => ScenarioEngine.MySql; }
public sealed class SqliteTangledReadFixture : TangledReadFixture { protected override ScenarioEngine Engine => ScenarioEngine.Sqlite; }

[Trait("Category", "Scenario")]
public sealed class SqlServerTangledGraphReadTests(SqlServerTangledReadFixture f) : TangledGraphReadTests(f), IClassFixture<SqlServerTangledReadFixture>;
[Trait("Category", "Scenario")]
public sealed class PostgresTangledGraphReadTests(PostgresTangledReadFixture f) : TangledGraphReadTests(f), IClassFixture<PostgresTangledReadFixture>;
[Trait("Category", "Scenario")]
public sealed class MySqlTangledGraphReadTests(MySqlTangledReadFixture f) : TangledGraphReadTests(f), IClassFixture<MySqlTangledReadFixture>;
[Trait("Category", "Scenario")]
public sealed class SqliteTangledGraphReadTests(SqliteTangledReadFixture f) : TangledGraphReadTests(f), IClassFixture<SqliteTangledReadFixture>;

/// <summary>
/// TangledGraph reads: every answer BifrostQL gives over GraphQL is compared with an oracle, either a
/// C# walk of <see cref="TangledSeed"/> or a direct SQL query (recursive CTEs for the graph walks,
/// plain ORDER BY for collation-dependent sorts) on the same database.
/// </summary>
public abstract class TangledGraphReadTests
{
    private readonly TangledReadFixture _fixture;

    protected TangledGraphReadTests(TangledReadFixture fixture) => _fixture = fixture;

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

    private Post? VisiblePost(int? id, string tenant)
        => id is null ? null : S.Posts.FirstOrDefault(p => p.Id == id && Visible(p, tenant));

    private User? VisibleUser(int id, string tenant) => S.Users.FirstOrDefault(u => u.Id == id && u.Tenant == tenant);

    // ------------------------------------------------------------------ reply chains

    private const string PostFragment = "fragment P on posts { __typename id title author: users { handle } }";

    private static string ParentChain(int depth)
        => depth == 0 ? "...P" : "...P parent: posts { " + ParentChain(depth - 1) + " }";

    private object? ExpectedParentChain(int? id, int depth, string tenant)
    {
        var p = VisiblePost(id, tenant);
        if (p is null)
            return null;
        var node = new Dictionary<string, object?>
        {
            ["__typename"] = "posts",
            ["id"] = p.Id,
            ["title"] = p.Title,
            ["author"] = VisibleUser(p.AuthorId, tenant) is { } u ? new { handle = u.Handle } : null,
        };
        if (depth > 0)
            node["parent"] = ExpectedParentChain(p.ReplyToId, depth - 1, tenant);
        return node;
    }

    [SkippableFact]
    public async Task Reply_chain_six_levels_up_through_aliases_and_fragments_matches_the_recursive_cte()
    {
        var query = $@"query Chain {{
            deep: posts(filter: {{ id: {{ _eq: 13 }} }}) {{ data {{ {ParentChain(6)} }} }}
            shallow: posts(filter: {{ id: {{ _eq: 9 }} }}) {{ data {{ {ParentChain(4)} }} }}
        }} {PostFragment}";
        var data = await Host.DataAsync(query, Acme);

        TangledAssert.Json(new[] { ExpectedParentChain(13, 6, Acme) }, data.GetProperty("deep").GetProperty("data"), "chain from post 13");
        TangledAssert.Json(new[] { ExpectedParentChain(9, 4, Acme) }, data.GetProperty("shallow").GetProperty("data"),
            "chain from post 9 stops at soft-deleted post 6");

        // The SQL oracle: walk reply_to_id with a recursive CTE, then cut at the first row the
        // caller cannot see. GraphQL's chain must be exactly that visible prefix.
        foreach (var (alias, start, depth) in new[] { ("deep", 13, 6), ("shallow", 9, 4) })
        {
            var cte = await ReplyChainCteAsync(start);
            var visible = cte.TakeWhile(r => r.Tenant == Acme && !r.Gone).Select(r => r.Id).Take(depth + 1).ToList();
            var graphql = new List<int>();
            var node = data.GetProperty(alias).GetProperty("data")[0];
            while (true)
            {
                graphql.Add(node.GetProperty("id").GetInt32());
                if (!node.TryGetProperty("parent", out var parent) || parent.ValueKind == JsonValueKind.Null)
                    break;
                node = parent;
            }
            graphql.Should().Equal(visible, $"[{Engine}] {alias}: GraphQL chain equals the CTE's visible prefix");
        }
        (await ReplyChainCteAsync(13)).Select(r => r.Id).Should().Equal(Enumerable.Range(0, 14).Reverse(),
            "control: the CTE walks the full 13-deep chain");
    }

    private async Task<List<(int Id, string Tenant, bool Gone)>> ReplyChainCteAsync(int start)
    {
        var db = Host.Db;
        var recursive = db.Engine == ScenarioEngine.SqlServer ? "" : "RECURSIVE ";
        var posts = db.Table("posts");
        var rows = await db.QueryAsync(
            $@"WITH {recursive}chain (id, reply_to_id, tenant_id, gone, depth) AS (
                 SELECT id, reply_to_id, tenant_id, CASE WHEN deleted_at IS NULL THEN 0 ELSE 1 END, 0 FROM {posts} WHERE id = @start
                 UNION ALL
                 SELECT p.id, p.reply_to_id, p.tenant_id, CASE WHEN p.deleted_at IS NULL THEN 0 ELSE 1 END, c.depth + 1
                 FROM {posts} p INNER JOIN chain c ON p.id = c.reply_to_id)
               SELECT id, tenant_id, gone FROM chain ORDER BY depth",
            ("@start", start));
        return rows.Select(r => (Convert.ToInt32(r[0]), (string)r[1]!, Convert.ToInt32(r[2]) == 1)).ToList();
    }

    private static string ChildTree(int depth)
        => depth == 0 ? "id" : "id kids: posts_children(sort: [seq_desc]) { total data { " + ChildTree(depth - 1) + " } }";

    private object ExpectedChildTree(Post p, int depth, string tenant)
    {
        var node = new Dictionary<string, object?> { ["id"] = p.Id };
        if (depth > 0)
        {
            var kids = S.Posts.Where(c => c.ReplyToId == p.Id && Visible(c, tenant)).OrderByDescending(c => c.Seq).ThenBy(c => c.Id).ToList();
            node["kids"] = new { total = kids.Count, data = kids.Select(k => ExpectedChildTree(k, depth - 1, tenant)).ToList() };
        }
        return node;
    }

    [SkippableFact]
    public async Task Reply_tree_five_levels_down_matches_the_seed_and_the_descendant_cte()
    {
        var data = await Host.DataAsync($"{{ posts(filter: {{ id: {{ _eq: 0 }} }}) {{ data {{ {ChildTree(5)} }} }} }}", Acme);
        var root = S.Posts.Single(p => p.Id == 0);
        TangledAssert.Json(new[] { ExpectedChildTree(root, 5, Acme) }, data.GetProperty("posts").GetProperty("data"), "reply tree under post 0");

        // CTE oracle: descendants of 0 within 5 hops, never passing through a row the caller cannot see.
        var db = Host.Db;
        var recursive = db.Engine == ScenarioEngine.SqlServer ? "" : "RECURSIVE ";
        var posts = db.Table("posts");
        var cte = await db.QueryAsync(
            $@"WITH {recursive}tree (id, depth) AS (
                 SELECT id, 0 FROM {posts} WHERE id = 0
                 UNION ALL
                 SELECT p.id, t.depth + 1 FROM {posts} p INNER JOIN tree t ON p.reply_to_id = t.id
                 WHERE t.depth < 5 AND p.tenant_id = @tenant AND p.deleted_at IS NULL)
               SELECT id FROM tree", ("@tenant", Acme));
        var expectedIds = cte.Select(r => Convert.ToInt32(r[0])).OrderBy(i => i).ToList();
        var seen = new List<int>();
        void Walk(JsonElement n)
        {
            seen.Add(n.GetProperty("id").GetInt32());
            if (n.TryGetProperty("kids", out var k))
                foreach (var c in k.GetProperty("data").EnumerateArray()) Walk(c);
        }
        Walk(data.GetProperty("posts").GetProperty("data")[0]);
        seen.OrderBy(i => i).Should().Equal(expectedIds, $"[{Engine}] the tree holds exactly the CTE's descendants");
        seen.Should().NotContain(new[] { 6, 7, 31 }, "soft-deleted 6 hides its subtree; zeta's 31 is another tenant's");
        seen.Should().Contain(5, "control: the chain reaches post 5");
    }

    [SkippableFact]
    public async Task A_cross_tenant_reply_shows_neither_side_to_the_other_tenant()
    {
        var zeta = await Host.DataAsync("{ posts(filter: { id: { _eq: 31 } }) { data { id reply_to_id parent: posts { id title } } } }", Zeta);
        TangledAssert.Json(new[] { new { id = 31, reply_to_id = (int?)2, parent = (object?)null } }, zeta.GetProperty("posts").GetProperty("data"),
            "zeta's post 31 points at acme post 2, which zeta cannot read");

        var acme = await Host.DataAsync("{ posts(filter: { id: { _eq: 2 } }) { data { id kids: posts_children { total data { id } } } } }", Acme);
        var expected = S.Posts.Where(p => p.ReplyToId == 2 && Visible(p, Acme)).Select(p => p.Id).OrderBy(i => i).ToList();
        expected.Should().NotBeEmpty("control: post 2 has acme replies");
        TangledAssert.Ids(acme.GetProperty("posts").GetProperty("data")[0].GetProperty("kids")).Should().Equal(expected);

        var filtered = await Host.DataAsync("{ posts(filter: { posts: { id: { _eq: 2 } } }) { data { id } } }", Zeta);
        TangledAssert.Ids(filtered.GetProperty("posts")).Should().BeEmpty("a relationship filter reads the parent with the parent's tenant scope");
    }

    // ------------------------------------------------------------------ commit DAG

    private const string CommitFragment = "fragment C on commits { repo_id sha seq message }";

    private static string ParentHops(int depth)
        => depth == 0 ? "...C" : "...C parents: commit_parents_by_repo_child_sha(sort: [ord_asc]) { total data { ord p: repo_parent_sha { " + ParentHops(depth - 1) + " } } }";

    private object ExpectedParentHops(Commit c, int depth)
    {
        var node = new Dictionary<string, object?> { ["repo_id"] = c.RepoId, ["sha"] = c.Sha, ["seq"] = c.Seq, ["message"] = c.Message };
        if (depth > 0)
        {
            var edges = S.CommitParents.Where(e => e.RepoId == c.RepoId && e.ChildSha == c.Sha).OrderBy(e => e.Ord).ToList();
            node["parents"] = new
            {
                total = edges.Count,
                data = edges.Select(e => new
                {
                    ord = e.Ord,
                    p = ExpectedParentHops(S.Commits.Single(x => x.RepoId == e.RepoId && x.Sha == e.ParentSha), depth - 1),
                }).ToList(),
            };
        }
        return node;
    }

    [SkippableTheory]
    [InlineData(0, 23)]
    [InlineData(1, 13)]
    [InlineData(1, 6)]
    [InlineData(2, 9)]
    public async Task Merge_dag_three_parent_hops_joins_on_both_halves_of_the_composite_key(int repo, int seq)
    {
        var data = await Host.DataAsync(
            $"{{ commits(filter: {{ repo_id: {{ _eq: {repo} }}, seq: {{ _eq: {seq} }} }}) {{ data {{ {ParentHops(3)} }} }} }} {CommitFragment}", Acme);
        var target = S.Commits.Single(c => c.RepoId == repo && c.Seq == seq);
        TangledAssert.Json(new[] { ExpectedParentHops(target, 3) }, data.GetProperty("commits").GetProperty("data"),
            $"three hops of parents above {repo}/{seq}");

        // Every commit in the answer belongs to the queried repo: the fork shares five shas with
        // its upstream, so a join on sha alone would pull the other repo's rows in.
        var repos = new HashSet<int>();
        void Walk(JsonElement n)
        {
            repos.Add(n.GetProperty("repo_id").GetInt32());
            if (n.TryGetProperty("parents", out var ps))
                foreach (var e in ps.GetProperty("data").EnumerateArray()) Walk(e.GetProperty("p"));
        }
        Walk(data.GetProperty("commits").GetProperty("data")[0]);
        repos.Should().Equal(repo);
    }

    [SkippableFact]
    public async Task Ancestor_sets_from_the_recursive_cte_match_the_seed_walk_and_merge_children_counts_match()
    {
        // Oracle cross-check first: the database's recursive CTE and the C# walk agree.
        var db = Host.Db;
        var recursive = db.Engine == ScenarioEngine.SqlServer ? "" : "RECURSIVE ";
        var edges = db.Table("commit_parents");
        foreach (var c in S.Commits.Where(c => c.RepoId == 1))
        {
            var rows = await db.QueryAsync(
                $@"WITH {recursive}anc (sha) AS (
                     SELECT parent_sha FROM {edges} WHERE repo_id = @repo AND child_sha = @sha
                     UNION ALL
                     SELECT e.parent_sha FROM {edges} e INNER JOIN anc a ON e.child_sha = a.sha WHERE e.repo_id = @repo)
                   SELECT DISTINCT sha FROM anc", ("@repo", c.RepoId), ("@sha", c.Sha));
            rows.Select(r => (string)r[0]!).ToHashSet().Should().BeEquivalentTo(S.Ancestors(c.RepoId, c.Sha), $"ancestors of 1/{c.Seq}");
        }

        // GraphQL: each commit's reverse edge collection (who lists it as a parent) and its
        // forward one, for every commit of the upstream and the fork.
        var data = await Host.DataAsync(
            @"{ commits(filter: { repo_id: { _in: [0, 1] } }, sort: [repo_id_asc, seq_asc], limit: -1) {
                  data { repo_id seq
                    up: commit_parents_by_repo_child_sha { total }
                    down: commit_parents_by_repo_parent_sha(sort: [child_sha_asc]) { total data { child_sha } } } } }", Acme);
        var expected = S.Commits.Where(c => c.RepoId is 0 or 1).OrderBy(c => c.RepoId).ThenBy(c => c.Seq).Select(c => new
        {
            repo_id = c.RepoId,
            seq = c.Seq,
            up = new { total = S.CommitParents.Count(e => e.RepoId == c.RepoId && e.ChildSha == c.Sha) },
            down = new
            {
                total = S.CommitParents.Count(e => e.RepoId == c.RepoId && e.ParentSha == c.Sha),
                data = S.CommitParents.Where(e => e.RepoId == c.RepoId && e.ParentSha == c.Sha)
                    .Select(e => e.ChildSha).OrderBy(s => s, StringComparer.Ordinal).Select(s => new { child_sha = s }).ToList(),
            },
        }).ToList();
        TangledAssert.Json(expected, data.GetProperty("commits").GetProperty("data"), "edge collections per commit");
        S.CommitParents.Should().Contain(e => e.Ord == 1, "control: the DAG has merges");
    }

    // ------------------------------------------------------------------ composite FK with NULL halves

    [SkippableFact]
    public async Task Reactions_with_a_null_half_of_their_composite_key_link_to_nothing()
    {
        var data = await Host.DataAsync(
            "{ reactions(sort: [id_asc], limit: -1) { data { id kind commit_repo_id commit_sha commits { repo_id sha seq } posts { id } } } }", Acme);
        var expected = S.Reactions.Where(r => r.Tenant == Acme).OrderBy(r => r.Id).Select(r =>
        {
            var c = r.CommitRepoId is { } repo && r.CommitSha is { } sha
                ? S.Commits.FirstOrDefault(x => x.RepoId == repo && x.Sha == sha && x.Tenant == Acme) : null;
            return new
            {
                id = r.Id,
                kind = r.Kind,
                commit_repo_id = r.CommitRepoId,
                commit_sha = r.CommitSha,
                commits = c is null ? null : new { repo_id = c.RepoId, sha = c.Sha, seq = c.Seq },
                posts = VisiblePost(r.PostId, Acme) is { } p ? new { id = p.Id } : null,
            };
        }).ToList();
        TangledAssert.Json(expected, data.GetProperty("reactions").GetProperty("data"), "every acme reaction with its links");
        S.Reactions.Should().Contain(r => r.Kind == "fork-copy" && r.CommitRepoId == 1, "control: a reaction on the fork's copy of a shared sha");

        var perCommit = await Host.DataAsync(
            "{ commits(filter: { repo_id: { _in: [0, 1] } }, sort: [repo_id_asc, seq_asc], limit: -1) { data { repo_id sha reactions(sort: [id_asc]) { data { id } } } } }", Acme);
        var expectedPerCommit = S.Commits.Where(c => c.RepoId is 0 or 1).OrderBy(c => c.RepoId).ThenBy(c => c.Seq).Select(c => new
        {
            repo_id = c.RepoId,
            sha = c.Sha,
            reactions = new
            {
                data = S.Reactions.Where(r => r.Tenant == Acme && r.CommitRepoId == c.RepoId && r.CommitSha == c.Sha)
                    .OrderBy(r => r.Id).Select(r => new { id = r.Id }).ToList(),
            },
        }).ToList();
        TangledAssert.Json(expectedPerCommit, perCommit.GetProperty("commits").GetProperty("data"), "no commit owns a half-null reaction");
    }

    // ------------------------------------------------------------------ self-referencing many-to-many

    /// <summary>
    /// The one bridge a self-referencing <c>many-to-many: users:follows</c> declares runs from
    /// <c>followee_id</c> to <c>follower_id</c> (the first foreign key by role name, ordinal), so
    /// <c>users.users</c> lists a user's followers.
    /// </summary>
    private List<int> Followers(int userId, string tenant) => S.Follows
        .Where(f => f.FolloweeId == userId && f.Tenant == tenant && f.DeletedAt is null && VisibleUser(f.FollowerId, tenant) is not null)
        .Select(f => f.FollowerId).Distinct().OrderBy(i => i).ToList();

    [SkippableTheory]
    [InlineData(Acme)]
    [InlineData(Zeta)]
    public async Task Follow_graph_through_the_junction_applies_its_soft_delete_and_tenant_filters_and_pages(string tenant)
    {
        var data = await Host.DataAsync(
            @"{ users(sort: [id_asc]) { data { id
                  followers: users(sort: [id_asc]) { total data { id handle } }
                  page: users(sort: [id_asc], limit: 2, offset: 1) { total data { id } }
                  neg: users(sort: [id_asc], limit: 2, offset: -7) { data { id } }
                  huge: users(sort: [id_asc], offset: 2147483647) { total data { id } }
                  none: users(limit: 0) { total data { id } } } } }", tenant);
        var expected = S.Users.Where(u => u.Tenant == tenant).OrderBy(u => u.Id).Select(u =>
        {
            var f = Followers(u.Id, tenant);
            return new
            {
                id = u.Id,
                followers = new { total = f.Count, data = f.Select(i => new { id = i, handle = S.Users.Single(x => x.Id == i).Handle }).ToList() },
                page = new { total = f.Count, data = f.Skip(1).Take(2).Select(i => new { id = i }).ToList() },
                neg = new { data = f.Take(2).Select(i => new { id = i }).ToList() },
                huge = new { total = f.Count, data = Array.Empty<object>() },
                none = new { total = f.Count, data = Array.Empty<object>() },
            };
        }).ToList();
        TangledAssert.Json(expected, data.GetProperty("users").GetProperty("data"), $"followers of every {tenant} user");

        if (tenant == Acme)
        {
            Followers(3, Acme).Should().NotContain(2, "control: the 2→3 junction row carries zeta's tenant");
            Followers(0, Acme).Should().HaveCountGreaterThan(3, "control: user 0 is followed widely");
            S.Follows.Should().Contain(f => f.DeletedAt != null && f.Tenant == Acme, "control: some follows are soft-deleted");
        }
    }

    [SkippableFact]
    public async Task Follow_rows_read_directly_honour_soft_delete_and_include_deleted()
    {
        var data = await Host.DataAsync(
            @"{ live: follows(sort: [follower_id_asc, followee_id_asc], limit: -1) { total data { follower_id followee_id } }
                all: follows(sort: [follower_id_asc, followee_id_asc], limit: -1, _includeDeleted: true) { total }
                gone: follows(limit: -1, _onlyDeleted: true) { total } }", Acme);
        var live = S.Follows.Where(f => f.Tenant == Acme && f.DeletedAt is null).OrderBy(f => f.FollowerId).ThenBy(f => f.FolloweeId).ToList();
        TangledAssert.Json(new { total = live.Count, data = live.Select(f => new { follower_id = f.FollowerId, followee_id = f.FolloweeId }).ToList() },
            data.GetProperty("live"), "live acme follows");
        data.GetProperty("all").GetProperty("total").GetInt32().Should().Be(S.Follows.Count(f => f.Tenant == Acme));
        data.GetProperty("gone").GetProperty("total").GetInt32().Should().Be(S.Follows.Count(f => f.Tenant == Acme && f.DeletedAt != null));
    }

    // ------------------------------------------------------------------ nested paging

    [SkippableTheory]
    [InlineData(2, 1)]
    [InlineData(3, -5)]
    [InlineData(5, 2147483647)]
    [InlineData(2147483647, 2)]
    [InlineData(-1, 0)]
    public async Task Nested_child_pages_with_odd_offsets_and_limits_match_the_seed(int limit, int offset)
    {
        var data = await Host.DataAsync(
            $@"{{ posts(sort: [id_asc], limit: -1) {{ data {{ id kids: posts_children(sort: [seq_asc], limit: {limit}, offset: {offset}) {{ total data {{ id }} }} }} }} }}", Acme);
        var max = limit is -1 or > 10000 ? 10000 : limit;
        var skip = Math.Max(0, offset);
        var expected = S.Posts.Where(p => Visible(p, Acme)).OrderBy(p => p.Id).Select(p =>
        {
            var kids = S.Posts.Where(c => c.ReplyToId == p.Id && Visible(c, Acme)).OrderBy(c => c.Seq).ThenBy(c => c.Id).ToList();
            return new { id = p.Id, kids = new { total = kids.Count, data = kids.Skip(skip).Take(max).Select(k => new { id = k.Id }).ToList() } };
        }).ToList();
        TangledAssert.Json(expected, data.GetProperty("posts").GetProperty("data"), $"children paged limit {limit} offset {offset}");
    }

    [SkippableTheory]
    [InlineData(3, 2147483647)]
    [InlineData(2147483647, 5)]
    public async Task Root_pages_with_extreme_offsets_and_limits_match_the_seed(int limit, int offset)
    {
        var data = await Host.DataAsync($"{{ posts(sort: [id_asc], limit: {limit}, offset: {offset}) {{ total data {{ id }} }} }}", Acme);
        var visible = S.Posts.Where(p => Visible(p, Acme)).OrderBy(p => p.Id).ToList();
        TangledAssert.Json(new { total = visible.Count, data = visible.Skip(offset).Take(Math.Min(limit, 10000)).Select(p => new { id = p.Id }).ToList() },
            data.GetProperty("posts"), "root page");
    }

    // ------------------------------------------------------------------ link sort

    [SkippableFact]
    public async Task Link_sort_through_to_one_links_matches_order_by_on_the_same_database()
    {
        var db = Host.Db;
        var data = await Host.DataAsync(
            @"{ commits(filter: { repo_id: { _in: [0, 1] } }, sort: [users__display_name_asc, repo_id_asc, seq_desc], limit: -1) { data { repo_id sha } }
                posts(sort: [posts__title_desc, id_asc], limit: -1) { data { id } } }", Acme);

        var commitRows = await db.QueryAsync(
            $@"SELECT c.repo_id, c.sha FROM {db.Table("commits")} c
               LEFT JOIN {db.Table("users")} u ON u.id = c.author_id AND u.tenant_id = @t
               WHERE c.tenant_id = @t AND c.repo_id IN (0, 1)
               ORDER BY u.display_name ASC, c.repo_id ASC, c.seq DESC, c.sha ASC", ("@t", Acme));
        TangledAssert.Json(commitRows.Select(r => new { repo_id = Convert.ToInt32(r[0]), sha = (string)r[1]! }).ToList(),
            data.GetProperty("commits").GetProperty("data"), "commits by author display name");

        // A reply whose parent is soft-deleted sorts with a NULL key, where the engine puts NULLs.
        var postRows = await db.QueryAsync(
            $@"SELECT c.id FROM {db.Table("posts")} c
               LEFT JOIN {db.Table("posts")} p ON p.id = c.reply_to_id AND p.tenant_id = @t AND p.deleted_at IS NULL
               WHERE c.tenant_id = @t AND c.deleted_at IS NULL
               ORDER BY p.title DESC, c.id ASC", ("@t", Acme));
        TangledAssert.Ids(data.GetProperty("posts")).Should().Equal(postRows.Select(r => Convert.ToInt32(r[0])), $"[{Engine}] posts by parent title");
    }

    [SkippableFact]
    public async Task Link_sorts_at_every_level_of_the_org_hierarchy_match_order_by()
    {
        var db = Host.Db;
        var data = await Host.DataAsync(
            @"{ teams(sort: [orgs__name_desc, id_asc]) { data { id
                  team_members(sort: [users__display_name_asc, id_asc]) { data { id
                    repos(sort: [team_members__role_asc, id_asc]) { data { id } } } } } } }", Acme);

        var teams = (await db.QueryAsync(
            $@"SELECT t.id FROM {db.Table("teams")} t LEFT JOIN {db.Table("orgs")} o ON o.id = t.org_id AND o.tenant_id = @t
               WHERE t.tenant_id = @t ORDER BY o.name DESC, t.id ASC", ("@t", Acme))).Select(r => Convert.ToInt32(r[0])).ToList();
        var members = (await db.QueryAsync(
            $@"SELECT m.team_id, m.id FROM {db.Table("team_members")} m LEFT JOIN {db.Table("users")} u ON u.id = m.user_id AND u.tenant_id = @t
               WHERE m.tenant_id = @t ORDER BY u.display_name ASC, m.id ASC", ("@t", Acme)))
            .Select(r => (Team: Convert.ToInt32(r[0]), Id: Convert.ToInt32(r[1]))).ToList();
        var expected = teams.Select(t => new
        {
            id = t,
            team_members = new
            {
                data = members.Where(m => m.Team == t).Select(m => new
                {
                    id = m.Id,
                    repos = new { data = S.Repos.Where(r => r.OwnerMemberId == m.Id && r.Tenant == Acme).OrderBy(r => r.Id).Select(r => new { id = r.Id }).ToList() },
                }).ToList(),
            },
        }).ToList();
        TangledAssert.Json(expected, data.GetProperty("teams").GetProperty("data"), "org → team → member → repo, each level link-sorted");
    }

    // ------------------------------------------------------------------ _agg across hops

    [SkippableTheory]
    [InlineData(Acme)]
    [InlineData(Zeta)]
    public async Task Aggregates_across_three_and_four_hops_match_the_seed(string tenant)
    {
        var data = await Host.DataAsync(
            @"{ orgs(sort: [id_asc]) { data { id
                  teams: _agg(value: { teams: { column: id } }, operation: Count)
                  repos: _agg(value: { teams: { team_members: { repos: { column: id } } } }, operation: Count)
                  commitSeq: _agg(value: { teams: { team_members: { repos: { commits: { column: seq } } } } }, operation: Sum) } }
                users(sort: [id_asc]) { data { id
                  outWeight: _agg(value: { follows_by_follower: { column: weight } }, operation: Sum)
                  outCount: _agg(value: { follows_by_follower: { column: weight } }, operation: Count) } } }", tenant);

        var expectedOrgs = S.Orgs.Where(o => o.Tenant == tenant).OrderBy(o => o.Id).Select(o =>
        {
            var teams = S.Teams.Where(t => t.OrgId == o.Id && t.Tenant == tenant).ToList();
            var members = S.Members.Where(m => m.Tenant == tenant && teams.Any(t => t.Id == m.TeamId)).ToList();
            var repos = S.Repos.Where(r => r.Tenant == tenant && members.Any(m => m.Id == r.OwnerMemberId)).ToList();
            var commits = S.Commits.Where(c => c.Tenant == tenant && repos.Any(r => r.Id == c.RepoId)).ToList();
            return new { id = o.Id, teams = teams.Count, repos = repos.Count, commitSeq = commits.Count == 0 ? (int?)null : commits.Sum(c => c.Seq) };
        }).ToList();
        TangledAssert.Json(expectedOrgs, data.GetProperty("orgs").GetProperty("data"), "org rollups");

        var expectedUsers = S.Users.Where(u => u.Tenant == tenant).OrderBy(u => u.Id).Select(u =>
        {
            var live = S.Follows.Where(f => f.FollowerId == u.Id && f.Tenant == tenant && f.DeletedAt is null).ToList();
            return new { id = u.Id, outWeight = live.Count == 0 ? (int?)null : live.Sum(f => f.Weight), outCount = live.Count };
        }).ToList();
        TangledAssert.Json(expectedUsers, data.GetProperty("users").GetProperty("data"), "follow weight rollups skip soft-deleted and other-tenant junction rows");
    }

    // ------------------------------------------------------------------ unicode filters

    /// <summary>
    /// Which users <c>_icontains</c> finds, per engine. <c>ÉCOLE</c> is the case where the engines
    /// part: user 4 spells it e + U+0301, user 5 with precomposed é, user 6 in capitals, zeta's
    /// user 8 without the accent and user 9 with é.
    /// <list type="bullet">
    /// <item>PostgreSQL's ILIKE folds case under the database locale (en_US.utf8): 5, 6.</item>
    /// <item>SQL Server folds with LOWER() and compares under SQL_Latin1_General_CP1_CI_AS, which also
    /// equates the decomposed spelling: 4, 5, 6.</item>
    /// <item>MySQL's utf8mb4_0900_ai_ci ignores accents, so zeta's unaccented twin matches: 5, 6 / 8, 9.</item>
    /// <item>SQLite's LOWER() folds ASCII only (documented), so only the capitals match: 6.</item>
    /// </list>
    /// Every other pattern has no case to fold and matches the rows that contain it, except a
    /// pattern SQL Server's collation gives no weight (<see cref="IsWeightlessOnSqlServer"/>):
    /// there it matches every row of the caller's tenant.
    /// </summary>
    private int[] ExpectedIcontains(string pattern, string tenant)
    {
        if (Engine == ScenarioEngine.SqlServer && IsWeightlessOnSqlServer(pattern))
            return S.Users.Where(u => u.Tenant == tenant && u.DisplayName is not null).Select(u => u.Id).ToArray();
        if (pattern == "ÉCOLE")
        {
            return (Engine, tenant) switch
            {
                (ScenarioEngine.Postgres, Acme) => [5, 6],
                (ScenarioEngine.SqlServer, Acme) => [4, 5, 6],
                (ScenarioEngine.MySql, Acme) => [5, 6],
                (ScenarioEngine.Sqlite, Acme) => [6],
                (ScenarioEngine.MySql, Zeta) => [8, 9],
                (ScenarioEngine.Sqlite, Zeta) => [],
                (_, Zeta) => [9],
                _ => throw new ArgumentOutOfRangeException(nameof(tenant)),
            };
        }
        return S.Users.Where(u => u.Tenant == tenant && u.DisplayName.Contains(pattern, StringComparison.Ordinal)).Select(u => u.Id).ToArray();
    }

    /// <summary>
    /// SQL Server's SQL_Latin1_General_CP1_CI_AS gives a supplementary character (an emoji outside
    /// the BMP), the zero-width joiner and some BMP symbols no sort weight: every comparison under
    /// it (=, LIKE, a unique index) treats them as absent, so LOWER(col) LIKE LOWER('%😀🚀%') is
    /// LIKE '%%' and matches every row the caller may read. That is the engine's documented
    /// equality, as the decomposed ÉCOLE is; what must hold is that it never reaches another
    /// tenant's rows.
    /// </summary>
    private static bool IsWeightlessOnSqlServer(string pattern)
        => pattern.Any(char.IsSurrogate) || pattern.Contains('✨');

    [SkippableTheory]
    [InlineData("ÉCOLE", Acme)]
    [InlineData("ÉCOLE", Zeta)]
    [InlineData("😀🚀", Acme)]
    [InlineData("مرحبا", Acme)]
    [InlineData("שלום", Acme)]
    [InlineData("👨‍👩‍👧‍👦", Zeta)]
    [InlineData("👨‍👩‍👧‍👦", Acme)]
    public async Task Icontains_on_unicode_finds_the_engine_documented_rows_and_never_another_tenants(string pattern, string tenant)
    {
        var data = await Host.DataAsync(
            "query Q($p: String) { users(filter: { display_name: { _icontains: $p } }, sort: [id_asc]) { data { id tenant_id } } }", tenant, new { p = pattern });
        var ids = TangledAssert.Ids(data.GetProperty("users"));
        ids.Should().Equal(ExpectedIcontains(pattern, tenant).OrderBy(i => i), $"[{Engine}] _icontains {pattern} as {tenant}");
        data.GetProperty("users").GetProperty("data").EnumerateArray().Select(r => r.GetProperty("tenant_id").GetString()).Should().OnlyContain(t => t == tenant);
    }

    [SkippableFact]
    public async Task Icontains_on_markup_and_long_text_matches()
    {
        var data = await Host.DataAsync(
            @"{ markup: posts(filter: { title: { _icontains: ""</ITEM>"" } }) { data { id } }
                tail: users(filter: { bio: { _icontains: ""the-end"" } }) { data { id } } }", Acme);
        TangledAssert.Ids(data.GetProperty("markup")).Should().Equal(1);
        TangledAssert.Ids(data.GetProperty("tail")).Should().Equal(1);
    }

    [SkippableFact]
    public async Task Icontains_on_a_symbol_in_post_bodies_matches_the_bodies_that_hold_it()
    {
        var data = await Host.DataAsync(
            @"{ emoji: posts(filter: { body: { _icontains: ""✨"" } }, sort: [id_asc], limit: -1) { data { id tenant_id } } }", Acme);
        var holding = S.Posts.Where(p => Visible(p, Acme) && (p.Body ?? "").Contains('✨')).Select(p => p.Id).OrderBy(i => i).ToList();
        holding.Should().NotBeEmpty("control").And.HaveCountLessThan(S.Posts.Count(p => Visible(p, Acme)), "control: not every body holds it");
        // SQL Server gives ✨ no weight (IsWeightlessOnSqlServer): the pattern is '%%' there.
        var expected = Engine == ScenarioEngine.SqlServer
            ? S.Posts.Where(p => Visible(p, Acme) && p.Body is not null).Select(p => p.Id).OrderBy(i => i).ToList()
            : holding;
        TangledAssert.Ids(data.GetProperty("emoji")).Should().Equal(expected);
        data.GetProperty("emoji").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("tenant_id").GetString()).Should().OnlyContain(t => t == Acme);
    }

    // ------------------------------------------------------------------ filters across links

    [SkippableFact]
    public async Task Filters_across_one_and_two_to_one_hops_match_the_seed()
    {
        var data = await Host.DataAsync(
            @"{ byAuthor: posts(filter: { users: { handle: { _eq: ""zoe"" } } }, sort: [id_asc], limit: -1) { data { id } }
                byGrandAuthor: posts(filter: { posts: { users: { handle: { _eq: ""system"" } } } }, sort: [id_asc], limit: -1) { data { id } }
                mixed: commits(filter: { repo_id: { _eq: 1 }, users: { display_name: { _icontains: ""ZOë"" } } }, sort: [seq_asc]) { data { seq } }
                nested: users(sort: [id_asc]) { data { id posts(filter: { title: { _icontains: ""reply"" } }, sort: [seq_desc]) { data { id } } } } }", Acme);

        TangledAssert.Ids(data.GetProperty("byAuthor")).Should().Equal(S.Posts.Where(p => Visible(p, Acme) && p.AuthorId == 1).Select(p => p.Id).OrderBy(i => i));
        TangledAssert.Ids(data.GetProperty("byGrandAuthor")).Should().Equal(S.Posts
            .Where(p => Visible(p, Acme) && VisiblePost(p.ReplyToId, Acme) is { AuthorId: 0 }).Select(p => p.Id).OrderBy(i => i));
        var zoeSeqs = S.Commits.Where(c => c.RepoId == 1 && c.AuthorId == 1).Select(c => c.Seq).OrderBy(i => i).ToList();
        zoeSeqs.Should().NotBeEmpty("control");
        TangledAssert.Ids(data.GetProperty("mixed"), "seq").Should().Equal(zoeSeqs);

        var expectedNested = S.Users.Where(u => u.Tenant == Acme).OrderBy(u => u.Id).Select(u => new
        {
            id = u.Id,
            posts = new
            {
                data = S.Posts.Where(p => p.AuthorId == u.Id && Visible(p, Acme) && p.Title.Contains("reply", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(p => p.Seq).Select(p => new { id = p.Id }).ToList(),
            },
        }).ToList();
        TangledAssert.Json(expectedNested, data.GetProperty("nested").GetProperty("data"), "filtered child collections");
    }

    // ------------------------------------------------------------------ two schemas, one name

    [SkippableFact]
    public async Task Same_named_tables_in_two_schemas_resolve_to_their_own_rows()
    {
        if (!Host.Db.HasSchemas)
        {
            // MySQL reads one database, SQLite one file: there is no second schema to hold another
            // `posts`, and the API names no archive table.
            var reply = await Host.GqlAsync("{ archive_posts { data { id } } }", Acme);
            reply.TryGetProperty("errors", out var errors).Should().BeTrue($"[{Engine}] no archive table exists");
            errors[0].GetProperty("message").GetString().Should().Contain("archive_posts");
            return;
        }

        var data = await Host.DataAsync(
            @"{ pub: posts(filter: { id: { _lte: 10 } }, sort: [id_asc]) { data { id title } }
                arc: archive_posts(sort: [id_asc]) { data { id title author: users { id } } }
                arcGone: archive_posts(_onlyDeleted: true) { data { id } }
                users(filter: { id: { _eq: 1 } }) { data { id archive_posts(sort: [id_asc]) { data { id title } } posts(sort: [id_asc]) { data { id title } } } } }", Acme);
        TangledAssert.Json(S.Posts.Where(p => p.Id <= 10 && Visible(p, Acme)).OrderBy(p => p.Id).Select(p => new { id = p.Id, title = p.Title }).ToList(),
            data.GetProperty("pub").GetProperty("data"), "public posts");
        TangledAssert.Json(S.ArchivePosts.Where(p => Visible(p, Acme)).OrderBy(p => p.Id).Select(p => new { id = p.Id, title = p.Title, author = new { id = p.AuthorId } }).ToList(),
            data.GetProperty("arc").GetProperty("data"), "archive posts, its own soft delete and tenant");
        TangledAssert.Ids(data.GetProperty("arcGone")).Should().Equal(4);
        var user1 = data.GetProperty("users").GetProperty("data")[0];
        TangledAssert.Json(S.ArchivePosts.Where(p => p.AuthorId == 1 && Visible(p, Acme)).OrderBy(p => p.Id).Select(p => new { id = p.Id, title = p.Title }).ToList(),
            user1.GetProperty("archive_posts").GetProperty("data"), "user → archive.posts");
        TangledAssert.Json(S.Posts.Where(p => p.AuthorId == 1 && Visible(p, Acme)).OrderBy(p => p.Id).Select(p => new { id = p.Id, title = p.Title }).ToList(),
            user1.GetProperty("posts").GetProperty("data"), "user → public.posts");
    }

    // ------------------------------------------------------------------ unicode round trip + tenant

    [SkippableTheory]
    [InlineData(Acme)]
    [InlineData(Zeta)]
    public async Task Every_unicode_value_round_trips_exactly_and_only_the_callers_tenant_answers(string tenant)
    {
        var data = await Host.DataAsync(
            @"{ users(sort: [id_asc]) { data { id tenant_id handle display_name bio } }
                orgs(sort: [id_asc]) { data { id name } }
                tags(sort: [id_asc]) { data { id label } }
                repos(sort: [id_asc]) { data { id name } }
                commits(limit: -1) { total }
                reactions(limit: -1, sort: [id_asc]) { data { id kind } }
                posts(sort: [id_asc], limit: -1, _includeDeleted: true) { data { id title body } } }", tenant);
        TangledAssert.Json(S.Users.Where(u => u.Tenant == tenant).Select(u => new { id = u.Id, tenant_id = u.Tenant, handle = u.Handle, display_name = u.DisplayName, bio = u.Bio }).ToList(),
            data.GetProperty("users").GetProperty("data"), "users");
        TangledAssert.Json(S.Orgs.Where(o => o.Tenant == tenant).Select(o => new { id = o.Id, name = o.Name }).ToList(), data.GetProperty("orgs").GetProperty("data"), "orgs");
        TangledAssert.Json(S.Tags.Select(t => new { id = t.Id, label = t.Label }).ToList(), data.GetProperty("tags").GetProperty("data"), "tags are global");
        TangledAssert.Json(S.Repos.Where(r => r.Tenant == tenant).Select(r => new { id = r.Id, name = r.Name }).ToList(), data.GetProperty("repos").GetProperty("data"), "repos");
        data.GetProperty("commits").GetProperty("total").GetInt32().Should().Be(S.Commits.Count(c => c.Tenant == tenant));
        TangledAssert.Json(S.Reactions.Where(r => r.Tenant == tenant).OrderBy(r => r.Id).Select(r => new { id = r.Id, kind = r.Kind }).ToList(),
            data.GetProperty("reactions").GetProperty("data"), "reactions");
        TangledAssert.Json(S.Posts.Where(p => p.Tenant == tenant).OrderBy(p => p.Id).Select(p => new { id = p.Id, title = p.Title, body = p.Body }).ToList(),
            data.GetProperty("posts").GetProperty("data"), "posts incl. deleted");
        if (tenant == Acme)
            data.GetProperty("users").GetProperty("data")[1].GetProperty("bio").GetString()!.Length.Should().Be(LongBio.Length).And.BeGreaterThan(40_000);

        // Another tenant's key, asked for directly, is no row.
        var other = tenant == Acme ? 9 : 1;
        var byKey = await Host.DataAsync($"{{ users(_primaryKey: [\"{other}\"]) {{ data {{ id }} }} }}", tenant);
        TangledAssert.Ids(byKey.GetProperty("users")).Should().BeEmpty();
        var zero = await Host.DataAsync("{ users(_primaryKey: [\"0\"]) { data { id handle } } teams(_primaryKey: [\"0\"]) { data { id } } }", tenant);
        TangledAssert.Ids(zero.GetProperty("users")).Should().Equal(tenant == Acme ? new[] { 0 } : Array.Empty<int>(), "key 0 is a real acme row");
        TangledAssert.Ids(zero.GetProperty("teams")).Should().Equal(tenant == Acme ? new[] { 0 } : Array.Empty<int>());
    }
}
