using System.Net;
using System.Security.Claims;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Pgwire;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static BifrostQL.Integration.Test.Scenarios.TangledGraph.TangledSeed;

namespace BifrostQL.Integration.Test.Scenarios.TangledGraph;

/// <summary>
/// The non-GraphQL front doors over the TangledGraph seed: the syndication feed of posts whose
/// titles carry markup and control characters XML cannot hold, and pgwire driven by the real Npgsql
/// client, joining same-named tables in two schemas. Each answer is checked against the seed, and
/// pgwire against GraphQL on the same host.
/// </summary>
[Trait("Category", "Scenario")]
public sealed class TangledGraphFrontDoorTests
{
    // ------------------------------------------------------------------ feeds

    /// <summary>The XML 1.0 <c>Char</c> production, per Unicode scalar value.</summary>
    private static bool IsXmlChar(Rune r)
        => r.Value is 0x9 or 0xA or 0xD || (r.Value >= 0x20 && r.Value <= 0xD7FF)
           || (r.Value >= 0xE000 && r.Value <= 0xFFFD) || r.Value >= 0x10000;

    /// <summary>What a feed must carry for <paramref name="text"/>: every character XML 1.0 forbids replaced by U+FFFD.</summary>
    private static string XmlSafe(string text)
    {
        var sb = new StringBuilder();
        foreach (var r in text.EnumerateRunes())
            sb.Append(IsXmlChar(r) ? r.ToString() : "�");
        return sb.ToString();
    }

    private static XDocument ParseStrict(string body)
    {
        // CheckCharacters (the default) refuses a document that carries, or references, a character
        // XML 1.0 forbids: this is the "stays valid XML" check.
        using var reader = XmlReader.Create(new StringReader(body), new XmlReaderSettings { CheckCharacters = true, DtdProcessing = DtdProcessing.Prohibit });
        return XDocument.Load(reader);
    }

    [SkippableTheory]
    [InlineData(ScenarioEngine.SqlServer)]
    [InlineData(ScenarioEngine.Postgres)]
    [InlineData(ScenarioEngine.MySql)]
    [InlineData(ScenarioEngine.Sqlite)]
    public async Task Feeds_of_hostile_posts_stay_valid_xml_and_carry_exactly_the_callers_visible_posts(ScenarioEngine engine)
    {
        Skip.IfNot(TangledDb.IsAvailable(engine), engine == ScenarioEngine.Sqlite ? "" : TangledDb.NotAvailableReason(engine));
        await using var host = await TangledHost.StartAsync(engine, "tangled feeds");
        var s = host.Seed;
        var route = host.Db.HasSchemas ? $"/{host.Db.DefaultSchema}.posts" : "/posts";

        foreach (var tenant in new[] { Acme, Zeta })
        {
            var expected = s.Posts.Where(p => Visible(p, tenant)).OrderByDescending(p => p.PublishedAt).ThenBy(p => p.Id).ToList();

            var (rssStatus, rssBody, _) = await host.FeedAsync(route + ".rss", tenant);
            rssStatus.Should().Be(HttpStatusCode.OK, rssBody);
            var rss = ParseStrict(rssBody);
            var rssItems = rss.Descendants("item").ToList();
            rssItems.Select(i => i.Element("title")!.Value).Should().Equal(expected.Select(p => XmlSafe(p.Title)), $"[{engine}] RSS titles for {tenant}");
            rssItems.Select(i => i.Element("link")!.Value).Should().Equal(expected.Select(p => $"https://tangled.example.test/p/{p.Id}"));
            rssItems.Select(i => i.Element("description")?.Value).Should().Equal(expected.Select(p => p.Body is null ? null : XmlSafe(p.Body)));

            var (atomStatus, atomBody, _) = await host.FeedAsync(route + ".atom", tenant);
            atomStatus.Should().Be(HttpStatusCode.OK, atomBody);
            XNamespace a = "http://www.w3.org/2005/Atom";
            var entries = ParseStrict(atomBody).Descendants(a + "entry").ToList();
            entries.Select(e => e.Element(a + "title")!.Value).Should().Equal(expected.Select(p => XmlSafe(p.Title)), $"[{engine}] Atom titles for {tenant}");
            entries.Select(e => e.Element(a + "id")!.Value).Should().OnlyHaveUniqueItems();
        }

        // Control: the hostile title really carries what XML forbids, and the feed replaced it.
        s.Posts.Single(p => p.Id == 1).Title.Should().Contain(XmlForbidden);

        if (host.Db.HasSchemas)
        {
            // A bare `posts` names two tables; the feed answers it like a feed that does not exist.
            var (ambiguous, _, _) = await host.FeedAsync("/posts.rss", Acme);
            ambiguous.Should().Be(HttpStatusCode.NotFound);

            var (status, body, _) = await host.FeedAsync("/archive_posts.rss", Acme);
            status.Should().Be(HttpStatusCode.OK, body);
            ParseStrict(body).Descendants("item").Select(i => i.Element("title")!.Value).Should().Equal(
                s.ArchivePosts.Where(p => Visible(p, Acme)).OrderByDescending(p => p.PublishedAt).ThenBy(p => p.Id).Select(p => p.Title));
        }
    }

    // ------------------------------------------------------------------ pgwire

    private const string PgPassword = "tangled-pg-secret";

    private sealed class Logins : IPgCredentialStore
    {
        private readonly Dictionary<string, PgLogin> _logins = new(StringComparer.Ordinal)
        {
            ["acme_reader"] = Login("acme-reader", Acme),
            ["zeta_reader"] = Login("zeta-reader", Zeta),
        };

        private static PgLogin Login(string subject, string tenant) => new(PgScramVerifier.Derive(PgPassword),
            new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, subject),
                new Claim(LocalAuthClaims.Tenant, tenant),
            }, "pgwire")));

        public Task<PgLogin?> FindAsync(string username, CancellationToken cancellationToken)
            => Task.FromResult(_logins.TryGetValue(username, out var login) ? login : null);
    }

    private static NpgsqlDataSource Connect(TangledHost host, string user)
    {
        var builder = new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder
    {
        Host = "127.0.0.1",
        Port = host.PgwirePort!.Value,
        Username = user,
        Password = PgPassword,
        Database = "tangled",
        SslMode = SslMode.Require,
        Pooling = false,
        Timeout = 15,
        CommandTimeout = 30,
    }.ConnectionString);
        // pgwire emulates the catalog for BI tools, but the driver's own type-loading query is not
        // what this scenario tests: load no types and read with the built-in mappings.
        builder.ConfigureTypeLoading(t => t.EnableTypeLoading(false));
        return builder.Build();
    }

    private static async Task<List<object?[]>> PgQueryAsync(NpgsqlConnection conn, string sql)
    {
        // pgwire's extended protocol answers in TEXT format only (documented in the pgwire guide);
        // Npgsql asks for binary results unless told the result types are unknown.
        await using var cmd = new NpgsqlCommand(sql, conn) { AllResultTypesAreUnknown = true };
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    [SkippableTheory]
    [InlineData(ScenarioEngine.SqlServer)]
    [InlineData(ScenarioEngine.Postgres)]
    [InlineData(ScenarioEngine.MySql)]
    [InlineData(ScenarioEngine.Sqlite)]
    public async Task Pgwire_joins_resolve_the_right_same_named_table_and_agree_with_graphql(ScenarioEngine engine)
    {
        Skip.IfNot(TangledDb.IsAvailable(engine), engine == ScenarioEngine.Sqlite ? "" : TangledDb.NotAvailableReason(engine));
        await using var host = await TangledHost.StartAsync(engine, "tangled pgwire", services => services.AddSingleton<IPgCredentialStore, Logins>());
        var s = host.Seed;
        var d = host.Db.DefaultSchema;

        await using var acmeSource = Connect(host, "acme_reader");
        await using var acme = await acmeSource.OpenConnectionAsync();

        // The documented refusal: Npgsql's default binary result format is refused with 0A000.
        await using (var binary = new NpgsqlCommand($"SELECT id FROM {d}.users WHERE id = 1", acme))
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => binary.ExecuteScalarAsync());
            refused.SqlState.Should().Be("0A000");
            refused.MessageText.Should().Contain("binary result format");
        }

        // public/dbo posts joined to their author.
        var pub = await PgQueryAsync(acme,
            $"SELECT p.id, p.title, u.handle FROM {d}.posts p JOIN {d}.users u ON p.author_id = u.id ORDER BY p.id");
        var expectedPub = s.Posts.Where(p => Visible(p, Acme)).OrderBy(p => p.Id)
            .Select(p => (p.Id, p.Title, s.Users.Single(u => u.Id == p.AuthorId).Handle)).ToList();
        pub.Select(r => (Convert.ToInt32(r[0]), (string)r[1]!, (string)r[2]!)).Should().Equal(expectedPub, $"[{engine}] {d}.posts ⋈ users");

        // The same rows through GraphQL on the same host.
        var gql = await host.DataAsync("{ posts(sort: [id_asc], limit: -1) { data { id title users { handle } } } }", Acme);
        gql.GetProperty("posts").GetProperty("data").EnumerateArray()
            .Select(r => (r.GetProperty("id").GetInt32(), r.GetProperty("title").GetString()!, r.GetProperty("users").GetProperty("handle").GetString()!))
            .Should().Equal(expectedPub, "GraphQL agrees with pgwire");

        // A self-join on the reply link: each visible reply with its visible parent's title.
        var replies = await PgQueryAsync(acme,
            $"SELECT c.id, p.title FROM {d}.posts c JOIN {d}.posts p ON c.reply_to_id = p.id WHERE c.id >= 10 ORDER BY c.id");
        var expectedReplies = s.Posts.Where(c => c.Id >= 10 && Visible(c, Acme) && c.ReplyToId is { } r && s.Posts.Any(p => p.Id == r && Visible(p, Acme)))
            .OrderBy(c => c.Id).Select(c => (c.Id, s.Posts.Single(p => p.Id == c.ReplyToId).Title)).ToList();
        replies.Select(r => (Convert.ToInt32(r[0]), (string)r[1]!)).Should().Equal(expectedReplies, $"[{engine}] posts ⋈ posts");

        if (host.Db.HasSchemas)
        {
            var arc = await PgQueryAsync(acme,
                $"SELECT p.id, p.title, u.handle FROM archive.posts p JOIN {d}.users u ON p.author_id = u.id ORDER BY p.id");
            arc.Select(r => (Convert.ToInt32(r[0]), (string)r[1]!, (string)r[2]!)).Should().Equal(
                s.ArchivePosts.Where(p => Visible(p, Acme)).OrderBy(p => p.Id).Select(p => (p.Id, p.Title, s.Users.Single(u => u.Id == p.AuthorId).Handle)),
                $"[{engine}] archive.posts ⋈ users reads the archive table");

            // A bare name in two schemas is refused, not guessed.
            var ex = await Assert.ThrowsAsync<PostgresException>(() => PgQueryAsync(acme, "SELECT id FROM posts"));
            ex.SqlState.Should().Be("42601");
            ex.MessageText.Should().Contain("ambiguous");
        }
        else
        {
            (await PgQueryAsync(acme, "SELECT id FROM posts ORDER BY id")).Select(r => Convert.ToInt32(r[0]))
                .Should().Equal(s.Posts.Where(p => Visible(p, Acme)).Select(p => p.Id).OrderBy(i => i));
        }

        // Unicode filter on the wire, as a bound parameter.
        // Unknown-typed parameters go in text format, as pgwire requires.
        await using (var cmd = new NpgsqlCommand($"SELECT id FROM {d}.users WHERE display_name = $1", acme) { AllResultTypesAreUnknown = true })
        {
            cmd.Parameters.Add(new NpgsqlParameter { Value = "مرحبا بالعالم", NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Unknown });
            var ids = new List<int>();
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) ids.Add(Convert.ToInt32(reader.GetString(0)));
            ids.Should().Equal(2);
        }

        // Tenant isolation on the wire: zeta's reader sees only zeta rows through every join.
        await using var zetaSource = Connect(host, "zeta_reader");
        await using var zeta = await zetaSource.OpenConnectionAsync();
        var zpub = await PgQueryAsync(zeta, $"SELECT p.id, u.tenant_id FROM {d}.posts p JOIN {d}.users u ON p.author_id = u.id ORDER BY p.id");
        zpub.Select(r => Convert.ToInt32(r[0])).Should().Equal(s.Posts.Where(p => Visible(p, Zeta)).Select(p => p.Id).OrderBy(i => i));
        zpub.Select(r => (string)r[1]!).Should().OnlyContain(t => t == Zeta);
        var zusers = await PgQueryAsync(zeta, $"SELECT id FROM {d}.users WHERE id <= 7");
        zusers.Should().BeEmpty("acme's users are invisible to zeta");
        if (host.Db.HasSchemas)
            (await PgQueryAsync(zeta, "SELECT id FROM archive.posts ORDER BY id")).Select(r => Convert.ToInt32(r[0])).Should().Equal(9);
    }
}
