using System.Security.Cryptography;
using System.Text;

namespace BifrostQL.Integration.Test.Scenarios.TangledGraph;

public sealed record Org(int Id, string Tenant, string Name);
public sealed record Team(int Id, int OrgId, string Tenant, string Name);
public sealed record User(int Id, string Tenant, string Handle, string DisplayName, string? Bio);
public sealed record TeamMember(int Id, int TeamId, int UserId, string Tenant, string Role);
public sealed record Repo(int Id, int OwnerMemberId, string Tenant, string Name);
public sealed record Commit(int RepoId, string Sha, string Tenant, int AuthorId, string Message, int Seq);
public sealed record CommitParent(int RepoId, string ChildSha, string ParentSha, string Tenant, int Ord);
public sealed record Tag(int Id, string Label);
public sealed record CommitTag(int RepoId, string Sha, int TagId);
public sealed record Post(int Id, string Tenant, int AuthorId, int? ReplyToId, string Title, string? Body, int Seq, DateTime PublishedAt, DateTime? DeletedAt);
public sealed record PostTag(int PostId, int TagId);
public sealed record Follow(int FollowerId, int FolloweeId, string Tenant, int Weight, int SinceSeq, DateTime? DeletedAt);
public sealed record Reaction(int Id, string Tenant, int UserId, int? PostId, int? CommitRepoId, string? CommitSha, string Kind);

/// <summary>
/// The TangledGraph seed: a social network (users, a self-referencing follow graph with a
/// soft-deleting, tenant-scoped junction, reply chains 13 deep) crossed with a git-like commit DAG
/// (composite key <c>(repo_id, sha)</c>, multi-parent merges, diamonds, and a fork that shares
/// shas with its upstream, so a join on <c>sha</c> alone would duplicate rows).
///
/// <para>Everything is generated from <see cref="Seed"/>, so the C# oracle and the database hold the
/// same rows. Two tenants, <c>acme</c> and <c>zeta</c>. Key value 0 is meaningful on orgs, teams,
/// users, members, repos, tags and posts. Text carries emoji, RTL, combining marks, control
/// characters XML 1.0 forbids, and a 40 000-character bio.</para>
/// </summary>
public sealed class TangledSeed
{
    public const int Seed = 20261204;
    public const string Acme = "acme";
    public const string Zeta = "zeta";

    /// <summary>Control characters XML 1.0 cannot carry, even as character references.</summary>
    public const string XmlForbidden = "\u0001\u0008\u000B\u000C\u001F";

    public const string HostileTitle = "Breaking </item></channel>]]><script>alert('x')</script> & \"q\" " + XmlForbidden + " end 🚀";

    public static readonly string LongBio = BuildLongBio();

    public List<Org> Orgs { get; } = new();
    public List<Team> Teams { get; } = new();
    public List<User> Users { get; } = new();
    public List<TeamMember> Members { get; } = new();
    public List<Repo> Repos { get; } = new();
    public List<Commit> Commits { get; } = new();
    public List<CommitParent> CommitParents { get; } = new();
    public List<Tag> Tags { get; } = new();
    public List<CommitTag> CommitTags { get; } = new();
    public List<Post> Posts { get; } = new();
    public List<Post> ArchivePosts { get; } = new();
    public List<PostTag> PostTags { get; } = new();
    public List<Follow> Follows { get; } = new();
    public List<Reaction> Reactions { get; } = new();

    public static TangledSeed Build() => new(Seed);

    private TangledSeed(int seed)
    {
        var rng = new Random(seed);

        Orgs.Add(new Org(0, Acme, "Acme Ünïcode Org 🏢"));
        Orgs.Add(new Org(1, Acme, "منظمة أكمي"));
        Orgs.Add(new Org(2, Zeta, "Zeta ζ Org"));

        Teams.Add(new Team(0, 0, Acme, "Core ⚙️"));
        Teams.Add(new Team(1, 0, Acme, "צוות"));
        Teams.Add(new Team(2, 1, Acme, "Platform"));
        Teams.Add(new Team(3, 1, Acme, "Empty team"));
        Teams.Add(new Team(4, 2, Zeta, "Zeta core"));
        Teams.Add(new Team(5, 2, Zeta, "Zeta ops"));

        Users.Add(new User(0, Acme, "system", "System ⚙️ root", null));
        Users.Add(new User(1, Acme, "zoe", "Zoë 😀🚀", LongBio));
        Users.Add(new User(2, Acme, "rtl_ar", "مرحبا بالعالم", "نص عربي"));
        Users.Add(new User(3, Acme, "rtl_he", "שלום עולם", null));
        Users.Add(new User(4, Acme, "combining", "école decomposed", null));
        Users.Add(new User(5, Acme, "precomposed", "école précomposée", null));
        Users.Add(new User(6, Acme, "upper", "ÉCOLE MAJUSCULE", null));
        Users.Add(new User(7, Acme, "ctl", "ctl\u0001\u001F\u007Fname", "bio\u0008with\u000Bcontrols"));
        Users.Add(new User(8, Zeta, "ascii_ecole", "ecole sans accent", null));
        Users.Add(new User(9, Zeta, "zeta_ecole", "école zeta twin", null));
        Users.Add(new User(10, Zeta, "family", "👨‍👩‍👧‍👦 family ZWJ", null));
        Users.Add(new User(11, Zeta, "rlo", "‮evil RLO override", null));

        // Members: every acme user in one or two acme teams; team 3 stays empty.
        var memberId = 0;
        foreach (var u in Users)
        {
            var teams = u.Tenant == Acme ? new[] { 0, 1, 2 } : new[] { 4, 5 };
            var first = teams[u.Id % teams.Length];
            Members.Add(new TeamMember(memberId++, first, u.Id, u.Tenant, u.Id % 3 == 0 ? "lead" : "dev"));
            if (u.Id % 2 == 0)
            {
                var second = teams[(u.Id + 1) % teams.Length];
                Members.Add(new TeamMember(memberId++, second, u.Id, u.Tenant, "dev"));
            }
        }

        // Repos owned by members (org → team → member → repo).
        Repos.Add(new Repo(0, MemberOf(0).Id, Acme, "upstream 🌳"));
        Repos.Add(new Repo(1, MemberOf(1).Id, Acme, "fork of upstream"));
        Repos.Add(new Repo(2, MemberOf(2).Id, Acme, "مستودع"));
        Repos.Add(new Repo(3, MemberOf(8).Id, Zeta, "zeta repo"));

        Tags.Add(new Tag(0, "untagged-zero"));
        Tags.Add(new Tag(1, "release 🚀"));
        Tags.Add(new Tag(2, "שחרור"));
        Tags.Add(new Tag(3, "hotfix"));
        Tags.Add(new Tag(4, "étiquette"));

        BuildDag(rng, repoId: 0, count: 24, Acme, sharedPrefixFrom: null);
        BuildDag(rng, repoId: 1, count: 14, Acme, sharedPrefixFrom: 0);
        BuildDag(rng, repoId: 2, count: 10, Acme, sharedPrefixFrom: null);
        BuildDag(rng, repoId: 3, count: 8, Zeta, sharedPrefixFrom: null);

        foreach (var c in Commits)
        {
            if (c.Seq != 0 && rng.Next(4) == 0)
                CommitTags.Add(new CommitTag(c.RepoId, c.Sha, rng.Next(Tags.Count)));
        }

        BuildPosts(rng);
        BuildFollows(rng);
        BuildReactions(rng);
    }

    private TeamMember MemberOf(int userId) => Members.First(m => m.UserId == userId);

    /// <summary>
    /// A DAG per repo. Commit 0 is the root; each later commit has its predecessor as first parent
    /// and, one time in three, a second (merge) parent picked from older commits, sometimes a third
    /// (octopus). Diamonds follow. A fork copies its upstream's first five commits, shas included.
    /// </summary>
    private void BuildDag(Random rng, int repoId, int count, string tenant, int? sharedPrefixFrom)
    {
        var shas = new List<string>();
        var authors = Users.Where(u => u.Tenant == tenant).Select(u => u.Id).ToArray();
        for (var i = 0; i < count; i++)
        {
            var sha = sharedPrefixFrom is { } from && i < 5
                ? Commits.First(c => c.RepoId == from && c.Seq == i).Sha
                : Sha1($"{repoId}:{i}");
            shas.Add(sha);
            var message = (i % 5) switch
            {
                0 => $"commit {i} r{repoId} 🚀 launch",
                1 => $"إصلاح {i} r{repoId}",
                2 => $"merge {i} école",
                3 => $"fix {i} ÉCOLE bug",
                _ => $"plain {i} r{repoId}",
            };
            Commits.Add(new Commit(repoId, sha, tenant, authors[(i + repoId) % authors.Length], message, i));
            if (i == 0)
                continue;

            var parents = new List<string> { shas[i - 1] };
            if (i >= 3 && rng.Next(3) == 0)
            {
                var extra = shas[rng.Next(i - 1)];
                if (!parents.Contains(extra)) parents.Add(extra);
                if (i >= 6 && rng.Next(3) == 0)
                {
                    var third = shas[rng.Next(i - 1)];
                    if (!parents.Contains(third)) parents.Add(third);
                }
            }
            for (var p = 0; p < parents.Count; p++)
                CommitParents.Add(new CommitParent(repoId, sha, parents[p], tenant, p));
        }
    }

    private static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

    private void BuildPosts(Random rng)
    {
        // Chain: post 0 ← 1 ← 2 … ← 13 (13 replies deep), all acme. Post 6 is soft-deleted, so its
        // child's reply_to link reads null and its own children vanish from post 5's replies.
        for (var i = 0; i <= 13; i++)
        {
            var title = i switch
            {
                0 => "Root post zero 🌱",
                1 => HostileTitle,
                2 => "مرحبا reply two",
                3 => "école reply three",
                4 => "ÉCOLE reply four",
                5 => "école reply five",
                _ => $"chain reply {i}",
            };
            var body = i == 7 ? LongBio : $"body {i} ‫نص‬ ✨";
            Posts.Add(new Post(i, Acme, i % 8, i == 0 ? null : i - 1, title, body, i,
                Epoch.AddHours(i), i == 6 ? Epoch.AddDays(30) : null));
        }

        // Branches off the chain (acme), ids 14..21.
        for (var i = 14; i <= 21; i++)
        {
            var parent = rng.Next(0, i);
            if (parent == 6) parent = 5;
            Posts.Add(new Post(i, Acme, rng.Next(8), parent, $"branch {i} 🌿", i == 15 ? null : $"branch body {i}", i,
                Epoch.AddHours(i), i == 20 ? Epoch.AddDays(31) : null));
        }

        // Zeta posts: 30..35. Post 31 replies to acme post 2, across tenants.
        for (var i = 30; i <= 35; i++)
        {
            var title = i == 33 ? "école zeta post" : $"zeta post {i}";
            Posts.Add(new Post(i, Zeta, 8 + (i % 4), i == 31 ? 2 : i == 30 ? null : 30, title, $"zeta body {i}", i,
                Epoch.AddHours(i), null));
        }

        // archive.posts reuses public ids with different text, so reading the wrong table shows.
        for (var i = 0; i <= 10; i++)
        {
            ArchivePosts.Add(new Post(i, i == 9 ? Zeta : Acme, i == 9 ? 8 : i % 8, null,
                $"ARCHIVED {i} 📦", $"archive body {i}", 100 + i, Epoch.AddDays(-i - 1),
                i == 4 ? Epoch.AddDays(-1) : null));
        }

        foreach (var p in Posts)
        {
            foreach (var t in Tags)
            {
                if ((p.Id + t.Id * 3) % 4 == 0)
                    PostTags.Add(new PostTag(p.Id, t.Id));
            }
        }
    }

    private void BuildFollows(Random rng)
    {
        var acme = Users.Where(u => u.Tenant == Acme).Select(u => u.Id).ToArray();
        var zeta = Users.Where(u => u.Tenant == Zeta).Select(u => u.Id).ToArray();
        var seq = 0;
        foreach (var group in new[] { acme, zeta })
        {
            foreach (var a in group)
            {
                foreach (var b in group)
                {
                    if (a == b || rng.Next(3) != 0)
                        continue;
                    var tenant = group == acme ? Acme : Zeta;
                    DateTime? deleted = rng.Next(5) == 0 ? Epoch.AddDays(2) : null;
                    Follows.Add(new Follow(a, b, tenant, rng.Next(1, 10), seq++, deleted));
                }
            }
        }

        // Everyone follows the system user 0 (key 0 as a junction target), and 0 follows 1.
        foreach (var a in acme.Where(a => a != 0 && !Follows.Any(f => f.FollowerId == a && f.FolloweeId == 0)))
            Follows.Add(new Follow(a, 0, Acme, 5, seq++, null));
        if (!Follows.Any(f => f.FollowerId == 0 && f.FolloweeId == 1))
            Follows.Add(new Follow(0, 1, Acme, 7, seq++, null));

        // A junction row between two acme users that carries zeta's tenant: acme must not see it
        // through users.users, and zeta must not see the acme users behind it.
        Follows.RemoveAll(f => f.FollowerId == 2 && f.FolloweeId == 3);
        Follows.Add(new Follow(2, 3, Zeta, 9, seq++, null));
    }

    private void BuildReactions(Random rng)
    {
        var id = 0;
        string[] kinds = { "👍", "❤️", "🎉", "👨‍👩‍👧", "+1", "שמח" };
        foreach (var p in Posts.Where(p => p.Id % 3 == 0))
        {
            var user = p.Tenant == Acme ? rng.Next(8) : 8 + rng.Next(4);
            Reactions.Add(new Reaction(id++, p.Tenant, user, p.Id, null, null, kinds[id % kinds.Length]));
        }
        foreach (var c in Commits.Where(c => c.Seq % 4 == 1))
        {
            var user = c.Tenant == Acme ? rng.Next(8) : 8 + rng.Next(4);
            Reactions.Add(new Reaction(id++, c.Tenant, user, null, c.RepoId, c.Sha, kinds[id % kinds.Length]));
        }

        // Partial composite FKs: one half NULL. MATCH SIMPLE lets the database keep them, and no
        // commit owns them: the to-one link reads null and no commit's reactions list them.
        Reactions.Add(new Reaction(id++, Acme, 1, null, 0, null, "half-repo"));
        Reactions.Add(new Reaction(id++, Acme, 2, null, null, Commits.First(c => c.RepoId == 0 && c.Seq == 1).Sha, "half-sha"));
        // The repo-0 sha that the fork shares, pointed at the fork: must join to repo 1's copy only.
        Reactions.Add(new Reaction(id++, Acme, 3, null, 1, Commits.First(c => c.RepoId == 0 && c.Seq == 2).Sha, "fork-copy"));
    }

    public static string Sha1(string input)
        => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();

    private static string BuildLongBio()
    {
        var sb = new StringBuilder();
        string[] pieces = { "long 🚀 ", "مرحبا ", "é ", "שלום ", "ascii text ", "👨‍👩‍👧‍👦 " };
        var i = 0;
        while (sb.Length < 40_000)
            sb.Append(pieces[i++ % pieces.Length]);
        sb.Append("THE-END");
        return sb.ToString();
    }

    // ---------------- oracle helpers ----------------

    public static bool Visible(Post p, string tenant) => p.Tenant == tenant && p.DeletedAt is null;

    /// <summary>Every ancestor of a commit (excluding itself), by walking the parent edges.</summary>
    public HashSet<string> Ancestors(int repoId, string sha)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>();
        stack.Push(sha);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            foreach (var e in CommitParents.Where(e => e.RepoId == repoId && e.ChildSha == cur))
            {
                if (seen.Add(e.ParentSha))
                    stack.Push(e.ParentSha);
            }
        }
        return seen;
    }
}
