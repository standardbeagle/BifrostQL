using System.Text.Json;
using FluentAssertions;
using static BifrostQL.Integration.Test.Scenarios.TangledGraph.TangledSeed;

namespace BifrostQL.Integration.Test.Scenarios.TangledGraph;

public abstract class TangledWriteFixture : TangledReadFixture;

public sealed class SqlServerTangledWriteFixture : TangledWriteFixture { protected override ScenarioEngine Engine => ScenarioEngine.SqlServer; }
public sealed class PostgresTangledWriteFixture : TangledWriteFixture { protected override ScenarioEngine Engine => ScenarioEngine.Postgres; }
public sealed class MySqlTangledWriteFixture : TangledWriteFixture { protected override ScenarioEngine Engine => ScenarioEngine.MySql; }
public sealed class SqliteTangledWriteFixture : TangledWriteFixture { protected override ScenarioEngine Engine => ScenarioEngine.Sqlite; }

[Trait("Category", "Scenario")]
public sealed class SqlServerTangledGraphWriteTests(SqlServerTangledWriteFixture f) : TangledGraphWriteTests(f), IClassFixture<SqlServerTangledWriteFixture>;
[Trait("Category", "Scenario")]
public sealed class PostgresTangledGraphWriteTests(PostgresTangledWriteFixture f) : TangledGraphWriteTests(f), IClassFixture<PostgresTangledWriteFixture>;
[Trait("Category", "Scenario")]
public sealed class MySqlTangledGraphWriteTests(MySqlTangledWriteFixture f) : TangledGraphWriteTests(f), IClassFixture<MySqlTangledWriteFixture>;
[Trait("Category", "Scenario")]
public sealed class SqliteTangledGraphWriteTests(SqliteTangledWriteFixture f) : TangledGraphWriteTests(f), IClassFixture<SqliteTangledWriteFixture>;

/// <summary>
/// TangledGraph writes, on their own database per engine. Each fact touches rows no other fact in the
/// class touches, so they share the database; each checks its outcome with direct SQL.
/// </summary>
public abstract class TangledGraphWriteTests
{
    private const string GenericForeignKeyMessage = "The change refers to a record that does not exist, or removes one that is still referenced.";

    private readonly TangledReadFixture _fixture;

    protected TangledGraphWriteTests(TangledReadFixture fixture) => _fixture = fixture;

    private TangledHost Host
    {
        get
        {
            Skip.If(_fixture.Host is null, _fixture.SkipReason);
            return _fixture.Host!;
        }
    }

    private TangledSeed S => Host.Seed;
    private TangledDb Db => Host.Db;
    private bool NamesConstraints => Db.Engine != ScenarioEngine.Sqlite;

    private string Sha(int repo, int seq) => S.Commits.Single(c => c.RepoId == repo && c.Seq == seq).Sha;

    private static JsonElement SingleError(JsonElement reply)
    {
        reply.TryGetProperty("errors", out var errors).Should().BeTrue("expected an error: " + reply.GetRawText());
        errors.GetArrayLength().Should().Be(1, reply.GetRawText());
        return errors[0];
    }

    /// <summary>
    /// A foreign-key refusal: <c>FOREIGN_KEY_VIOLATION</c>, worded by <c>constraint-messages</c> where the
    /// engine names the constraint. SQLite names none, so it keeps the generic sentence and no
    /// <c>constraint</c> extension (documented under "Constraint violations").
    /// </summary>
    private void AssertForeignKeyRefusal(JsonElement reply, string constraint, string? message)
    {
        var error = SingleError(reply);
        var ext = error.GetProperty("extensions");
        ext.GetProperty("code").GetString().Should().Be("FOREIGN_KEY_VIOLATION", error.GetRawText());
        if (NamesConstraints)
        {
            error.GetProperty("message").GetString().Should().Be(message ?? GenericForeignKeyMessage);
            ext.GetProperty("constraint").GetString().Should().BeEquivalentTo(constraint);
        }
        else
        {
            error.GetProperty("message").GetString().Should().Be(GenericForeignKeyMessage);
            ext.TryGetProperty("constraint", out _).Should().BeFalse("SQLite names no foreign-key constraint");
        }
    }

    /// <summary>
    /// A write naming a row the caller's tenant cannot see: the tenant foreign-key check refuses it
    /// before the database does, with <c>ACCESS_DENIED</c> and one sentence whether the row is
    /// missing or another tenant's (documented under multi-tenant writes). The database's own
    /// foreign key, and its <c>constraint-messages</c> wording, never sees the statement.
    /// </summary>
    private static void AssertTenantReferenceRefusal(JsonElement reply)
    {
        var error = SingleError(reply);
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("ACCESS_DENIED", error.GetRawText());
        error.GetProperty("message").GetString().Should().Be(BifrostQL.Core.Modules.TenantForeignKeyMutationTransformer.RefusalMessage);
    }

    [SkippableFact]
    public async Task A_save_tree_creates_a_parent_commit_a_merge_child_its_edges_and_tags_in_one_call()
    {
        var p = Sha1("save:parent");
        var c = Sha1("save:child");
        var oldTip = Sha(2, 9);
        var reply = await Host.GqlAsync($@"mutation {{ repos(save: {{ id: 2, name: ""مستودع renamed 🌲"",
            commits: [
              {{ sha: ""{p}"", author_id: 0, message: ""new parent é"", seq: 100 }},
              {{ sha: ""{c}"", author_id: 1, message: ""merge 🚀 שלום"", seq: 101,
                 commit_parents_by_repo_child_sha: [ {{ parent_sha: ""{oldTip}"", ord: 0 }}, {{ parent_sha: ""{p}"", ord: 1 }} ],
                 commit_tags: [ {{ tag_id: 0 }}, {{ tag_id: 1 }} ] }}
            ] }}) }}", Acme);
        reply.TryGetProperty("errors", out var errors).Should().BeFalse(reply.GetRawText());
        reply.GetProperty("data").GetProperty("repos").GetInt32().Should().Be(2);

        // Direct SQL: the keys flowed down (repo_id into both commits, the composite (repo_id, sha)
        // into the edges and tags) and the tenant column was stamped on every tenant table.
        var commits = await Db.QueryAsync($"SELECT sha, tenant_id, seq FROM {Db.Table("commits")} WHERE repo_id = 2 AND seq >= 100 ORDER BY seq");
        commits.Select(r => ((string)r[0]!, (string)r[1]!, Convert.ToInt32(r[2]))).Should().Equal((p, Acme, 100), (c, Acme, 101));
        var edges = await Db.QueryAsync($"SELECT parent_sha, ord, tenant_id FROM {Db.Table("commit_parents")} WHERE repo_id = 2 AND child_sha = @c ORDER BY ord", ("@c", c));
        edges.Select(r => ((string)r[0]!, Convert.ToInt32(r[1]), (string)r[2]!)).Should().Equal((oldTip, 0, Acme), (p, 1, Acme));
        var tags = await Db.QueryAsync($"SELECT tag_id FROM {Db.Table("commit_tags")} WHERE repo_id = 2 AND sha = @c ORDER BY tag_id", ("@c", c));
        tags.Select(r => Convert.ToInt32(r[0])).Should().Equal(0, 1);
        (await Db.QueryAsync($"SELECT name FROM {Db.Table("repos")} WHERE id = 2"))[0][0].Should().Be("مستودع renamed 🌲");

        // GraphQL reads the new diamond back.
        var data = await Host.DataAsync($@"{{ commits(_primaryKey: [""2"", ""{c}""]) {{ data {{ message
            commit_parents_by_repo_child_sha(sort: [ord_asc]) {{ data {{ ord repo_parent_sha {{ seq message }} }} }}
            commit_tags(sort: [tag_id_asc]) {{ data {{ tags {{ id label }} }} }} }} }} }}", Acme);
        TangledAssert.Json(new[]
        {
            new
            {
                message = "merge 🚀 שלום",
                commit_parents_by_repo_child_sha = new { data = new object[]
                {
                    new { ord = 0, repo_parent_sha = new { seq = 9, message = S.Commits.Single(x => x.RepoId == 2 && x.Seq == 9).Message } },
                    new { ord = 1, repo_parent_sha = new { seq = 100, message = "new parent é" } },
                } },
                commit_tags = new { data = new object[] { new { tags = new { id = 0, label = "untagged-zero" } }, new { tags = new { id = 1, label = "release 🚀" } } } },
            },
        }, data.GetProperty("commits").GetProperty("data"), "the saved merge commit");
    }

    [SkippableFact]
    public async Task A_save_tree_naming_a_missing_parent_is_refused_whole()
    {
        var q = Sha1("save:orphan-sibling");
        var r = Sha1("save:orphan");
        // An update node must set a non-key column (SaveTreeBuilder): a key-only anchor is refused.
        var anchorOnly = await Host.GqlAsync($@"mutation {{ repos(save: {{ id: 2,
            commits: [ {{ sha: ""{q}"", author_id: 0, message: ""sibling"", seq: 200 }} ] }}) }}", Acme);
        SingleError(anchorOnly).GetProperty("message").GetString().Should().Be("An update node for 'repos' must set at least one non-key column.");

        var reply = await Host.GqlAsync($@"mutation {{ repos(save: {{ id: 2, name: ""orphan attempt (rolled back)"",
            commits: [
              {{ sha: ""{q}"", author_id: 0, message: ""sibling"", seq: 200 }},
              {{ sha: ""{r}"", author_id: 0, message: ""orphan"", seq: 201,
                 commit_parents_by_repo_child_sha: [ {{ parent_sha: ""{Sha1("nowhere")}"", ord: 0 }} ] }}
            ] }}) }}", Acme);
        // commits is tenant-scoped, so the missing parent is refused by the tenant foreign-key check.
        AssertTenantReferenceRefusal(reply);
        (await Db.ScalarAsync($"SELECT COUNT(*) FROM {Db.Table("commits")} WHERE repo_id = 2 AND seq >= 200")).Should().Be(0, "the whole tree rolled back");
    }

    [SkippableFact]
    public async Task Deleting_a_commit_that_is_still_a_parent_is_refused_with_the_worded_message()
    {
        var root = Sha(2, 0);
        S.CommitTags.Should().NotContain(t => t.RepoId == 2 && t.Sha == root, "control: only the parent edge references the root");
        var reply = await Host.GqlAsync($@"mutation {{ commits(delete: {{ repo_id: 2, sha: ""{root}"" }}) }}", Acme);
        AssertForeignKeyRefusal(reply, TangledSchema.CommitParentFk, TangledSchema.CommitParentMessage);
        (await Db.ScalarAsync($"SELECT COUNT(*) FROM {Db.Table("commits")} WHERE repo_id = 2 AND sha = @s", ("@s", root))).Should().Be(1);
    }

    [SkippableFact]
    public async Task Deleting_team_zero_with_members_is_refused_and_an_empty_team_deletes()
    {
        var refused = await Host.GqlAsync("mutation { teams(delete: { id: 0 }) }", Acme);
        AssertForeignKeyRefusal(refused, TangledSchema.TeamMembersTeamFk, TangledSchema.TeamMembersMessage);
        (await Db.ScalarAsync($"SELECT COUNT(*) FROM {Db.Table("teams")} WHERE id = 0")).Should().Be(1);

        var deleted = await Host.GqlAsync("mutation { teams(delete: { id: 3 }) }", Acme);
        deleted.TryGetProperty("errors", out _).Should().BeFalse(deleted.GetRawText());
        (await Db.ScalarAsync($"SELECT COUNT(*) FROM {Db.Table("teams")} WHERE id = 3")).Should().Be(0);

        // Another tenant cannot delete acme's team: no row is in its scope, so it deletes zero rows
        // (a keyed delete outside the caller's scope affects nothing and is not an error).
        var foreign = await Host.GqlAsync("mutation { teams(delete: { id: 2 }) }", Zeta);
        foreign.GetRawText().Should().Be("""{"data":{"teams":0}}""");
        (await Db.ScalarAsync($"SELECT COUNT(*) FROM {Db.Table("teams")} WHERE id = 2")).Should().Be(1);
    }

    [SkippableFact]
    public async Task Partial_updates_of_a_composite_foreign_key_merge_with_the_stored_half()
    {
        var halfRepo = S.Reactions.Single(r => r.Kind == "half-repo");
        var halfSha = S.Reactions.Single(r => r.Kind == "half-sha");
        var forkCopy = S.Reactions.Single(r => r.Kind == "fork-copy");

        // (0, NULL) + sha → (0, sha of 0/3): a whole, valid reference.
        var a = await Host.GqlAsync($@"mutation {{ reactions(update: {{ id: {halfRepo.Id}, commit_sha: ""{Sha(0, 3)}"" }}) }}", Acme);
        a.TryGetProperty("errors", out _).Should().BeFalse(a.GetRawText());

        // (NULL, sha of 0/1) + repo 1 → the fork's copy of that sha.
        var b = await Host.GqlAsync($@"mutation {{ reactions(update: {{ id: {halfSha.Id}, commit_repo_id: 1 }}) }}", Acme);
        b.TryGetProperty("errors", out _).Should().BeFalse(b.GetRawText());

        var data = await Host.DataAsync($@"{{ reactions(filter: {{ id: {{ _in: [{halfRepo.Id}, {halfSha.Id}] }} }}, sort: [id_asc]) {{ data {{ id commits {{ repo_id seq }} }} }} }}", Acme);
        TangledAssert.Json(new object[]
        {
            new { id = halfRepo.Id, commits = new { repo_id = 0, seq = 3 } },
            new { id = halfSha.Id, commits = new { repo_id = 1, seq = 1 } },
        }, data.GetProperty("reactions").GetProperty("data"), "both partial updates now link");

        // (1, sha) + a sha repo 1 does not have → the merged pair names no visible commit.
        var c = await Host.GqlAsync($@"mutation {{ reactions(update: {{ id: {forkCopy.Id}, commit_sha: ""{Sha1("missing")}"" }}) }}", Acme);
        AssertTenantReferenceRefusal(c);
        (await Db.QueryAsync($"SELECT commit_sha FROM {Db.Table("reactions")} WHERE id = {forkCopy.Id}"))[0][0].Should().Be(forkCopy.CommitSha);

        // Both halves pointed at zeta's commit: it exists, but not in acme's scope.
        var zetaSha = Sha(3, 0);
        var d = await Host.GqlAsync($@"mutation {{ reactions(update: {{ id: {forkCopy.Id}, commit_repo_id: 3, commit_sha: ""{zetaSha}"" }}) }}", Acme);
        AssertTenantReferenceRefusal(d);
        (await Db.QueryAsync($"SELECT commit_repo_id FROM {Db.Table("reactions")} WHERE id = {forkCopy.Id}"))[0][0]
            .Should().Match<object?>(v => Convert.ToInt32(v) == 1);
    }

    [SkippableFact]
    public async Task Save_on_key_zero_updates_and_wires_zero_into_its_children()
    {
        // Post 0 exists: a save carrying id 0 is an update, never an insert.
        var reply = await Host.GqlAsync(@"mutation { posts(save: { id: 0, title: ""Root zero ✏️ edited"" }) }", Acme);
        reply.TryGetProperty("errors", out _).Should().BeFalse(reply.GetRawText());
        (await Db.QueryAsync($"SELECT title FROM {Db.Table("posts")} WHERE id = 0"))[0][0].Should().Be("Root zero ✏️ edited");

        // User 0's new follow gets follower_id 0 from its parent.
        S.Follows.Should().NotContain(f => f.FollowerId == 0 && f.FolloweeId == 5, "control: 0 does not follow 5 yet");
        var follow = await Host.GqlAsync(@"mutation { users(save: { id: 0, bio: ""system account"", follows_by_follower: [ { followee_id: 5, weight: 3, since_seq: 999 } ] }) }", Acme);
        follow.TryGetProperty("errors", out _).Should().BeFalse(follow.GetRawText());
        var rows = await Db.QueryAsync($"SELECT follower_id, tenant_id, weight FROM {Db.Table("follows")} WHERE followee_id = 5 AND since_seq = 999");
        rows.Select(r => (Convert.ToInt32(r[0]), (string)r[1]!, Convert.ToInt32(r[2]))).Should().Equal((0, Acme, 3));

        var data = await Host.DataAsync("{ users(_primaryKey: [\"5\"]) { data { followers: users(sort: [id_asc]) { data { id } } } } }", Acme);
        TangledAssert.Ids(data.GetProperty("users").GetProperty("data")[0].GetProperty("followers")).Should().Contain(0);
    }
}
