using System.Data.Common;

namespace BifrostQL.Integration.Test.Scenarios.TangledGraph;

/// <summary>
/// DDL per engine, the metadata rules, and the seed loader. Every foreign key is named, because
/// <c>constraint-messages</c> words a refusal by the constraint's name.
/// </summary>
public static class TangledSchema
{
    public const string CommitParentFk = "fk_commit_parents_parent";
    public const string TeamMembersTeamFk = "fk_team_members_team";
    public const string CommitParentMessage = "This commit is still the parent of another commit.";
    public const string TeamMembersMessage = "This team still has members. Move them first.";

    private sealed record Types(string Int, string Str, string Text, string Date);

    private static Types TypesFor(ScenarioEngine engine) => engine switch
    {
        ScenarioEngine.SqlServer => new("INT", "NVARCHAR({0})", "NVARCHAR(MAX)", "DATETIME2(0)"),
        ScenarioEngine.Postgres => new("INT", "VARCHAR({0})", "TEXT", "TIMESTAMP(0)"),
        ScenarioEngine.MySql => new("INT", "VARCHAR({0})", "LONGTEXT", "DATETIME"),
        _ => new("INTEGER", "TEXT", "TEXT", "datetime"),
    };

    public static IReadOnlyList<string> Ddl(TangledDb db)
    {
        var t = TypesFor(db.Engine);
        string S(int n) => string.Format(t.Str, n);
        var I = t.Int;
        var T = t.Text;
        var D = t.Date;
        var tail = db.Engine == ScenarioEngine.MySql ? " ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci" : "";
        string Tb(string name, string? schema = null) => db.Table(name, schema);

        var list = new List<string>();
        if (db.HasSchemas)
            list.Add("CREATE SCHEMA archive");

        list.Add($@"CREATE TABLE {Tb("orgs")} (
            id {I} NOT NULL PRIMARY KEY, tenant_id {S(20)} NOT NULL, name {S(200)} NOT NULL){tail}");
        list.Add($@"CREATE TABLE {Tb("teams")} (
            id {I} NOT NULL PRIMARY KEY, org_id {I} NOT NULL, tenant_id {S(20)} NOT NULL, name {S(200)} NOT NULL,
            CONSTRAINT fk_teams_org FOREIGN KEY (org_id) REFERENCES {Tb("orgs")} (id)){tail}");
        list.Add($@"CREATE TABLE {Tb("users")} (
            id {I} NOT NULL PRIMARY KEY, tenant_id {S(20)} NOT NULL, handle {S(100)} NOT NULL,
            display_name {S(400)} NOT NULL, bio {T} NULL){tail}");
        list.Add($@"CREATE TABLE {Tb("team_members")} (
            id {I} NOT NULL PRIMARY KEY, team_id {I} NOT NULL, user_id {I} NOT NULL, tenant_id {S(20)} NOT NULL, role {S(20)} NOT NULL,
            CONSTRAINT {TeamMembersTeamFk} FOREIGN KEY (team_id) REFERENCES {Tb("teams")} (id),
            CONSTRAINT fk_team_members_user FOREIGN KEY (user_id) REFERENCES {Tb("users")} (id)){tail}");
        list.Add($@"CREATE TABLE {Tb("repos")} (
            id {I} NOT NULL PRIMARY KEY, owner_member_id {I} NOT NULL, tenant_id {S(20)} NOT NULL, name {S(200)} NOT NULL,
            CONSTRAINT fk_repos_owner FOREIGN KEY (owner_member_id) REFERENCES {Tb("team_members")} (id)){tail}");
        list.Add($@"CREATE TABLE {Tb("commits")} (
            repo_id {I} NOT NULL, sha {S(40)} NOT NULL, tenant_id {S(20)} NOT NULL, author_id {I} NOT NULL,
            message {S(400)} NOT NULL, seq {I} NOT NULL,
            CONSTRAINT pk_commits PRIMARY KEY (repo_id, sha),
            CONSTRAINT fk_commits_repo FOREIGN KEY (repo_id) REFERENCES {Tb("repos")} (id),
            CONSTRAINT fk_commits_author FOREIGN KEY (author_id) REFERENCES {Tb("users")} (id)){tail}");
        list.Add($@"CREATE TABLE {Tb("commit_parents")} (
            repo_id {I} NOT NULL, child_sha {S(40)} NOT NULL, parent_sha {S(40)} NOT NULL, tenant_id {S(20)} NOT NULL, ord {I} NOT NULL,
            CONSTRAINT pk_commit_parents PRIMARY KEY (repo_id, child_sha, parent_sha),
            CONSTRAINT fk_commit_parents_child FOREIGN KEY (repo_id, child_sha) REFERENCES {Tb("commits")} (repo_id, sha),
            CONSTRAINT {CommitParentFk} FOREIGN KEY (repo_id, parent_sha) REFERENCES {Tb("commits")} (repo_id, sha)){tail}");
        list.Add($@"CREATE TABLE {Tb("tags")} (
            id {I} NOT NULL PRIMARY KEY, label {S(100)} NOT NULL){tail}");
        list.Add($@"CREATE TABLE {Tb("commit_tags")} (
            repo_id {I} NOT NULL, sha {S(40)} NOT NULL, tag_id {I} NOT NULL,
            CONSTRAINT pk_commit_tags PRIMARY KEY (repo_id, sha, tag_id),
            CONSTRAINT fk_commit_tags_commit FOREIGN KEY (repo_id, sha) REFERENCES {Tb("commits")} (repo_id, sha),
            CONSTRAINT fk_commit_tags_tag FOREIGN KEY (tag_id) REFERENCES {Tb("tags")} (id)){tail}");
        list.Add($@"CREATE TABLE {Tb("posts")} (
            id {I} NOT NULL PRIMARY KEY, tenant_id {S(20)} NOT NULL, author_id {I} NOT NULL, reply_to_id {I} NULL,
            title {S(400)} NOT NULL, body {T} NULL, seq {I} NOT NULL, published_at {D} NOT NULL, deleted_at {D} NULL,
            CONSTRAINT fk_posts_author FOREIGN KEY (author_id) REFERENCES {Tb("users")} (id),
            CONSTRAINT fk_posts_reply_to FOREIGN KEY (reply_to_id) REFERENCES {Tb("posts")} (id)){tail}");
        list.Add($@"CREATE TABLE {Tb("post_tags")} (
            post_id {I} NOT NULL, tag_id {I} NOT NULL,
            CONSTRAINT pk_post_tags PRIMARY KEY (post_id, tag_id),
            CONSTRAINT fk_post_tags_post FOREIGN KEY (post_id) REFERENCES {Tb("posts")} (id),
            CONSTRAINT fk_post_tags_tag FOREIGN KEY (tag_id) REFERENCES {Tb("tags")} (id)){tail}");
        list.Add($@"CREATE TABLE {Tb("follows")} (
            follower_id {I} NOT NULL, followee_id {I} NOT NULL, tenant_id {S(20)} NOT NULL, weight {I} NOT NULL,
            since_seq {I} NOT NULL, deleted_at {D} NULL,
            CONSTRAINT pk_follows PRIMARY KEY (follower_id, followee_id),
            CONSTRAINT fk_follows_follower FOREIGN KEY (follower_id) REFERENCES {Tb("users")} (id),
            CONSTRAINT fk_follows_followee FOREIGN KEY (followee_id) REFERENCES {Tb("users")} (id)){tail}");
        list.Add($@"CREATE TABLE {Tb("reactions")} (
            id {I} NOT NULL PRIMARY KEY, tenant_id {S(20)} NOT NULL, user_id {I} NOT NULL, post_id {I} NULL,
            commit_repo_id {I} NULL, commit_sha {S(40)} NULL, kind {S(40)} NOT NULL,
            CONSTRAINT fk_reactions_user FOREIGN KEY (user_id) REFERENCES {Tb("users")} (id),
            CONSTRAINT fk_reactions_post FOREIGN KEY (post_id) REFERENCES {Tb("posts")} (id),
            CONSTRAINT fk_reactions_commit FOREIGN KEY (commit_repo_id, commit_sha) REFERENCES {Tb("commits")} (repo_id, sha)){tail}");
        if (db.HasSchemas)
        {
            list.Add($@"CREATE TABLE {Tb("posts", "archive")} (
                id {I} NOT NULL PRIMARY KEY, tenant_id {S(20)} NOT NULL, author_id {I} NOT NULL,
                title {S(400)} NOT NULL, body {T} NULL, seq {I} NOT NULL, published_at {D} NOT NULL, deleted_at {D} NULL,
                CONSTRAINT fk_archive_posts_author FOREIGN KEY (author_id) REFERENCES {Tb("users")} (id))");
        }
        return list;
    }

    /// <summary>The metadata rules the host loads.</summary>
    public static IReadOnlyList<string> Metadata(TangledDb db)
    {
        var d = db.DefaultSchema;
        var rules = new List<string>();
        if (db.HasSchemas)
            rules.Add($":root {{ schema-prefix: enabled; schema-prefix-default: {d} }}");
        foreach (var table in new[] { "orgs", "teams", "users", "team_members", "repos", "commits", "commit_parents", "posts", "follows", "reactions" })
            rules.Add($"{d}.{table} {{ tenant-filter: tenant_id }}");
        rules.Add($"{d}.posts {{ soft-delete: deleted_at }}");
        rules.Add($"{d}.follows {{ soft-delete: deleted_at }}");
        rules.Add($"{d}.users {{ many-to-many: users:follows }}");
        rules.Add($"{d}.commits {{ constraint-messages: {CommitParentFk} = {CommitParentMessage} }}");
        rules.Add($"{d}.teams {{ constraint-messages: {TeamMembersTeamFk} = {TeamMembersMessage} }}");
        rules.Add($"{d}.posts {{ feed-timestamp: published_at; feed-title: title; feed-body: body; feed-link: https://tangled.example.test/p/{{id}} }}");
        if (db.HasSchemas)
        {
            rules.Add("archive.posts { tenant-filter: tenant_id }");
            rules.Add("archive.posts { soft-delete: deleted_at }");
            rules.Add("archive.posts { feed-timestamp: published_at; feed-title: title; feed-body: body }");
        }
        return rules;
    }

    public static async Task CreateAndSeedAsync(TangledDb db, TangledSeed seed)
    {
        await using var conn = db.CreateConnection();
        await conn.OpenAsync();
        foreach (var statement in Ddl(db))
            await TangledDb.ExecuteAsync(conn, statement);

        await using var tx = await conn.BeginTransactionAsync();
        async Task Insert(string table, string? schema, string[] cols, IEnumerable<object?[]> rows)
        {
            var sql = $"INSERT INTO {db.Table(table, schema)} ({string.Join(", ", cols)}) VALUES ({string.Join(", ", cols.Select(c => "@" + c))})";
            foreach (var row in rows)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                for (var i = 0; i < cols.Length; i++)
                {
                    var p = cmd.CreateParameter();
                    p.ParameterName = "@" + cols[i];
                    p.Value = Convert(db.Engine, row[i]);
                    cmd.Parameters.Add(p);
                }
                await cmd.ExecuteNonQueryAsync();
            }
        }

        await Insert("orgs", null, new[] { "id", "tenant_id", "name" }, seed.Orgs.Select(o => new object?[] { o.Id, o.Tenant, o.Name }));
        await Insert("teams", null, new[] { "id", "org_id", "tenant_id", "name" }, seed.Teams.Select(o => new object?[] { o.Id, o.OrgId, o.Tenant, o.Name }));
        await Insert("users", null, new[] { "id", "tenant_id", "handle", "display_name", "bio" }, seed.Users.Select(o => new object?[] { o.Id, o.Tenant, o.Handle, o.DisplayName, o.Bio }));
        await Insert("team_members", null, new[] { "id", "team_id", "user_id", "tenant_id", "role" }, seed.Members.Select(o => new object?[] { o.Id, o.TeamId, o.UserId, o.Tenant, o.Role }));
        await Insert("repos", null, new[] { "id", "owner_member_id", "tenant_id", "name" }, seed.Repos.Select(o => new object?[] { o.Id, o.OwnerMemberId, o.Tenant, o.Name }));
        await Insert("commits", null, new[] { "repo_id", "sha", "tenant_id", "author_id", "message", "seq" }, seed.Commits.Select(o => new object?[] { o.RepoId, o.Sha, o.Tenant, o.AuthorId, o.Message, o.Seq }));
        await Insert("commit_parents", null, new[] { "repo_id", "child_sha", "parent_sha", "tenant_id", "ord" }, seed.CommitParents.Select(o => new object?[] { o.RepoId, o.ChildSha, o.ParentSha, o.Tenant, o.Ord }));
        await Insert("tags", null, new[] { "id", "label" }, seed.Tags.Select(o => new object?[] { o.Id, o.Label }));
        await Insert("commit_tags", null, new[] { "repo_id", "sha", "tag_id" }, seed.CommitTags.Select(o => new object?[] { o.RepoId, o.Sha, o.TagId }));
        // Parents before children: ids ascend along every reply chain.
        await Insert("posts", null, new[] { "id", "tenant_id", "author_id", "reply_to_id", "title", "body", "seq", "published_at", "deleted_at" },
            seed.Posts.OrderBy(p => p.Id).Select(o => new object?[] { o.Id, o.Tenant, o.AuthorId, o.ReplyToId, o.Title, o.Body, o.Seq, o.PublishedAt, o.DeletedAt }));
        await Insert("post_tags", null, new[] { "post_id", "tag_id" }, seed.PostTags.Select(o => new object?[] { o.PostId, o.TagId }));
        await Insert("follows", null, new[] { "follower_id", "followee_id", "tenant_id", "weight", "since_seq", "deleted_at" },
            seed.Follows.Select(o => new object?[] { o.FollowerId, o.FolloweeId, o.Tenant, o.Weight, o.SinceSeq, o.DeletedAt }));
        await Insert("reactions", null, new[] { "id", "tenant_id", "user_id", "post_id", "commit_repo_id", "commit_sha", "kind" },
            seed.Reactions.Select(o => new object?[] { o.Id, o.Tenant, o.UserId, o.PostId, o.CommitRepoId, o.CommitSha, o.Kind }));
        if (db.HasSchemas)
        {
            await Insert("posts", "archive", new[] { "id", "tenant_id", "author_id", "title", "body", "seq", "published_at", "deleted_at" },
                seed.ArchivePosts.Select(o => new object?[] { o.Id, o.Tenant, o.AuthorId, o.Title, o.Body, o.Seq, o.PublishedAt, o.DeletedAt }));
        }
        await tx.CommitAsync();
    }

    private static object Convert(ScenarioEngine engine, object? value) => value switch
    {
        null => DBNull.Value,
        // Microsoft.Data.Sqlite writes a DateTime as "yyyy-MM-dd HH:mm:ss"; write it explicitly so
        // the stored text never depends on the driver's default format.
        DateTime dt when engine == ScenarioEngine.Sqlite => dt.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
        _ => value,
    };
}
