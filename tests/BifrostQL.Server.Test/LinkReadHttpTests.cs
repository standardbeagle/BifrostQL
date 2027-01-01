using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Storage;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// X-30, a row read through a link without sign-in, end to end through <c>UseBifrostQL()</c> with
/// auth on: a view marked <c>link-read: token</c> beside a tenant table, a file view keyed by the
/// same token, <c>link-paths: /i/</c> in front of a hosted SPA, and a bearer-token sign-in.
/// </summary>
public sealed class LinkReadHttpTests : IAsyncLifetime
{
    // The column is NOCASE, so the database's own `=` also finds a case variant: only the exact,
    // constant-time re-check keeps that from reading the row.
    private const string Schema =
        "CREATE TABLE invoices (id INTEGER PRIMARY KEY, tenant_id TEXT NOT NULL, number TEXT NOT NULL, " +
        "  token TEXT COLLATE NOCASE NOT NULL, secret_note TEXT NULL, deleted_at TEXT NULL);" +
        "CREATE TABLE invoice_files (id INTEGER PRIMARY KEY, invoice_id INTEGER NOT NULL, attachment TEXT NULL);" +
        "CREATE VIEW invoice_link AS SELECT id, number, token, deleted_at FROM invoices;" +
        "CREATE VIEW invoice_link_files AS SELECT f.id AS id, i.token AS token, f.attachment AS attachment, i.secret_note AS note, i.deleted_at AS deleted_at " +
        "  FROM invoice_files f JOIN invoices i ON i.id = f.invoice_id;";

    private const string Token = "tok_A1b2C3d4E5f6G7h8I9j0K1l2M3n4O5p6";
    private const string OtherToken = "tok_Z9y8X7w6V5u4T3s2R1q0P9o8N7m6L5k4";
    private const string WrongToken = "tok_000000000000000000000000000000000";
    private const string DeletedToken = "tok_DELETEDdeleted0123456789abcdefgh";
    private const string Audience = "bifrost-api";
    private const string Issuer = "https://api-issuer.test";
    private const string SigningKey = "link-read-http-tests-key-0123456789abcdef";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"link-read-{Guid.NewGuid():N}.db");
    private readonly string _bucketDir = Path.Combine(Path.GetTempPath(), $"link-read-bucket-{Guid.NewGuid():N}");
    private readonly string _spaDir = Path.Combine(Path.GetTempPath(), $"link-read-spa-{Guid.NewGuid():N}");
    private readonly LogCapture _logs = new();
    private WebApplication _app = null!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_bucketDir);
        Directory.CreateDirectory(_spaDir);
        await File.WriteAllTextAsync(Path.Combine(_spaDir, "index.html"), "<html><body>spa-shell</body></html>");
        await ExecAsync(Schema +
            $"INSERT INTO invoices VALUES (1, 'acme', 'INV-1', '{Token}', 'acme only', NULL);" +
            $"INSERT INTO invoices VALUES (2, 'globex', 'INV-2', '{OtherToken}', 'globex only', NULL);" +
            $"INSERT INTO invoices VALUES (3, 'acme', 'INV-3', '{DeletedToken}', NULL, '2026-12-01');" +
            $"INSERT INTO invoice_files VALUES (30, 3, '{StoredFile("acme/deleted.pdf")}');" +
            $"INSERT INTO invoice_files VALUES (10, 1, '{StoredFile("acme/a.pdf")}');" +
            $"INSERT INTO invoice_files VALUES (11, 1, '{StoredFile("acme/b.pdf")}');" +
            $"INSERT INTO invoice_files VALUES (20, 2, '{StoredFile("globex/c.pdf")}');");
        _app = await StartAsync(_dbPath, _bucketDir, _spaDir, _logs, linkOptions: null);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
        Directory.Delete(_bucketDir, recursive: true);
        Directory.Delete(_spaDir, recursive: true);
    }

    private static string StoredFile(string key)
        => new FileMetadata { FileKey = key, OriginalName = Path.GetFileName(key), ContentType = "application/pdf", Size = 3, UploadedAt = DateTime.UtcNow }.ToJson();

    // ---- reads -------------------------------------------------------------------------------

    [Fact]
    public async Task Anonymous_ReadsTheRow_ByAnExactToken()
    {
        using var reply = await PostAsync($$"""{ invoice_link(filter: { token: { _eq: "{{Token}}" } }) { data { id number } total } }""");

        reply.StatusCode.Should().Be(HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
        var page = (await JsonAsync(reply)).GetProperty("data").GetProperty("invoice_link");
        page.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("number").GetString()).Should().Equal("INV-1");
        page.GetProperty("total").GetInt32().Should().Be(1);
        reply.Headers.CacheControl!.NoStore.Should().BeTrue();
        reply.Headers.GetValues("Referrer-Policy").Should().Equal("no-referrer");
    }

    [Fact]
    public async Task Anonymous_ReadsTheRow_WithTheTokenInAVariable_AndAnotherColumnAnded()
    {
        using var reply = await PostAsync(
            """query Q($t: String) { invoice_link(filter: { and: [{ token: { _eq: $t } }, { number: { _starts_with: "INV" } }] }) { data { number } } }""",
            new { t = Token });

        reply.StatusCode.Should().Be(HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
        Rows(await JsonAsync(reply), "invoice_link").Select(r => r.GetProperty("number").GetString()).Should().Equal("INV-1");
    }

    [Theory]
    [InlineData(WrongToken)]
    [InlineData("TOK_A1B2C3D4E5F6G7H8I9J0K1L2M3N4O5P6")] // the database's NOCASE = finds it; the exact match does not
    public async Task Anonymous_ReadsNothing_ByAnotherValue(string value)
    {
        using var reply = await PostAsync($$"""{ invoice_link(filter: { token: { _eq: "{{value}}" } }) { data { number } total } }""");

        reply.StatusCode.Should().Be(HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
        var json = await JsonAsync(reply);
        Rows(json, "invoice_link").Should().BeEmpty();
        json.GetProperty("data").GetProperty("invoice_link").GetProperty("total").GetInt32().Should().Be(0);
    }

    public static IEnumerable<object[]> Refused() => new[]
    {
        new object[] { "no filter", "{ invoice_link { data { number } } }" },
        new object[] { "_neq", $$"""{ invoice_link(filter: { token: { _neq: "{{WrongToken}}" } }) { data { number } } }""" },
        new object[] { "_in", $$"""{ invoice_link(filter: { token: { _in: ["{{Token}}"] } }) { data { number } } }""" },
        new object[] { "_contains", """{ invoice_link(filter: { token: { _contains: "tok_" } }) { data { number } } }""" },
        new object[] { "an or around the _eq", $$"""{ invoice_link(filter: { or: [{ token: { _eq: "{{Token}}" } }, { number: { _neq: "x" } }] }) { data { number } } }""" },
        new object[] { "a short value", $$"""{ invoice_link(filter: { token: { _eq: "{{Token[..31]}}" } }) { data { number } } }""" },
        new object[] { "offset", $$"""{ invoice_link(filter: { token: { _eq: "{{Token}}" } }, offset: 1) { total } }""" },
        new object[] { "more lookups than one request may hold", string.Concat("{ ", string.Join(" ",
            Enumerable.Range(0, 5).Select(i => $$"""a{{i}}: invoice_link(filter: { token: { _eq: "{{WrongToken}}" } }) { total }""")), " }") },
        new object[] { "lookups spread from a fragment", $$"""query { ...F ...F } fragment F on Query { a: invoice_link(filter: { token: { _eq: "{{WrongToken}}" } }) { total } b: invoice_link(filter: { token: { _eq: "{{WrongToken}}" } }) { total } c: invoice_link(filter: { token: { _eq: "{{WrongToken}}" } }) { total } d: invoice_link(filter: { token: { _eq: "{{WrongToken}}" } }) { total } e: invoice_link(filter: { token: { _eq: "{{WrongToken}}" } }) { total } }""" },
        new object[] { "_primaryKey", $$"""{ invoice_link(filter: { token: { _eq: "{{Token}}" } }, _primaryKey: ["2"]) { data { number } } }""" },
        new object[] { "the tenant table", "{ invoices { data { number secret_note } } }" },
        new object[] { "the tenant table by the token", $$"""{ invoices(filter: { token: { _eq: "{{Token}}" } }) { data { secret_note } } }""" },
        new object[] { "an aggregate", $$"""{ invoice_linkAggregate(filter: { token: { _eq: "{{Token}}" } }) { count } }""" },
        new object[] { "a mutation", $$"""mutation { invoices(update: { id: 1, number: "x" }) }""" },
        new object[] { "a mutation of the view", $$"""mutation { invoice_link(insert: { number: "x", token: "{{Token}}" }) }""" },
        new object[] { "a file sent with a new row", """mutation { invoice_link_files(insertWithFiles: { attachment: { content: "eA==", filename: "x.pdf" } }) }""" },
        new object[] { "introspection", "{ __schema { types { name } } }" },
        new object[] { "a link read beside the tenant table", $$"""{ invoice_link(filter: { token: { _eq: "{{Token}}" } }) { data { number } } invoices { data { number } } }""" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Anonymous_IsAnswered401_ForAnythingButALinkRead(string because, string query)
    {
        using var reply = await PostAsync(query);
        var body = await reply.Content.ReadAsStringAsync();

        reply.StatusCode.Should().Be(HttpStatusCode.Unauthorized, because + ": " + body);
        body.Should().Contain(LinkRead.RefusedMessage).And.NotContain("INV-").And.NotContain("acme");
        body.Should().NotContain(Token[..20], "a refusal never echoes the value it was sent");
    }

    [Fact]
    public async Task SignedInCaller_OfAnyAccount_ReadsNothingFromTheView()
    {
        foreach (var tenant in new[] { "acme", "globex" })
        {
            using var view = await PostAsync(
                $$"""{ invoice_link(filter: { token: { _eq: "{{Token}}" } }) { data { number } } }""", bearer: BearerToken(tenant));
            var json = await JsonAsync(view);
            json.TryGetProperty("errors", out var errors).Should().BeTrue(json.ToString());
            errors[0].GetProperty("message").GetString().Should().Be("Access denied by authorization policy.");
            json.GetProperty("data").GetProperty("invoice_link").ValueKind.Should().Be(JsonValueKind.Null);
        }

        // Control: the same caller reads its own tenant's table as before.
        using var own = await PostAsync("{ invoices { data { number } } }", bearer: BearerToken("acme"));
        var ownJson = await JsonAsync(own);
        ownJson.TryGetProperty("errors", out _).Should().BeFalse(ownJson.ToString());
        Rows(ownJson, "invoices").Select(r => r.GetProperty("number").GetString()).Should().Equal("INV-1", "INV-3");
    }

    // X-26: a signed-in caller holding the admin role read every account's link rows: with no
    // read line of the object's own, the empty-actions admin bypass let it through, and
    // `policy-default: deny` gives every such object an empty-actions policy. Only the link
    // caller, by its token, reads a link object its own lines do not open.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignedInAdmin_ReadsNothingFromTheView_WithOrWithoutDenyByDefault(bool denyByDefault)
    {
        var root = new List<string> { ":root { policy-admin-role: admin }" };
        if (denyByDefault)
            root.Add(":root { policy-default: deny }");
        await using var app = await StartAsync(_dbPath, _bucketDir, _spaDir, _logs, linkOptions: null, root);
        var client = app.GetTestClient();

        foreach (var tenant in new[] { "acme", "globex" })
        {
            var admin = BearerToken(tenant, role: "admin");
            foreach (var query in new[]
            {
                $$"""{ invoice_link(filter: { token: { _eq: "{{Token}}" } }) { data { number } } }""",
                "{ invoice_link { data { number } } }",
                "{ invoice_link_files { data { id note } } }",
            })
            {
                using var view = await PostAsync(query, bearer: admin, client: client);
                var body = await view.Content.ReadAsStringAsync();
                body.Should().NotContain("INV-", $"{tenant}'s admin reads no row: {query}").And.NotContain("acme only");
                var json = JsonDocument.Parse(body).RootElement;
                json.TryGetProperty("errors", out var errors).Should().BeTrue(body);
                errors[0].GetProperty("message").GetString().Should().Be("Access denied by authorization policy.");
                errors[0].GetProperty("extensions").GetProperty("code").GetString().Should().Be("ACCESS_DENIED", body);
            }

            using var download = await PostAsync(FileDownload("""recordId: "10" """), bearer: admin, client: client);
            (await download.Content.ReadAsStringAsync()).Should().NotContain("a.pdf", "nor a file through the view");
        }

        // Control: the admin bypass still holds on an ordinary table, and the tenant filter scopes it.
        using var own = await PostAsync("{ invoices { data { number } } }", bearer: BearerToken("acme", role: "admin"), client: client);
        var ownJson = await JsonAsync(own);
        ownJson.TryGetProperty("errors", out _).Should().BeFalse(ownJson.ToString());
        Rows(ownJson, "invoices").Select(r => r.GetProperty("number").GetString()).Should().Equal("INV-1", "INV-3");

        // And the link caller with a valid token still reads its one row.
        using var link = await PostAsync($$"""{ invoice_link(filter: { token: { _eq: "{{Token}}" } }) { data { number } } }""", client: client);
        link.StatusCode.Should().Be(HttpStatusCode.OK, await link.Content.ReadAsStringAsync());
        Rows(await JsonAsync(link), "invoice_link").Select(r => r.GetProperty("number").GetString()).Should().Equal("INV-1");
    }

    [Fact]
    public async Task SignedInCaller_ReadsTheView_OnlyThroughAReadLineOfItsOwn()
    {
        var root = new[]
        {
            ":root { policy-admin-role: admin }",
            ":root { policy-default: deny }",
            "main.invoice_link { policy-actions: read[support] }",
        };
        await using var app = await StartAsync(_dbPath, _bucketDir, _spaDir, _logs, linkOptions: null, root);
        var client = app.GetTestClient();
        const string query = "{ invoice_link { data { number } } }";

        foreach (var role in new[] { "support", "admin" })
        {
            using var opened = await PostAsync(query, bearer: BearerToken("acme", role), client: client);
            var json = await JsonAsync(opened);
            json.TryGetProperty("errors", out _).Should().BeFalse(json.ToString());
            Rows(json, "invoice_link").Select(r => r.GetProperty("number").GetString()).Should().Contain("INV-1", role);
        }

        using var member = await PostAsync(query, bearer: BearerToken("acme", "member"), client: client);
        var memberJson = await JsonAsync(member);
        memberJson.TryGetProperty("errors", out var errors).Should().BeTrue(memberJson.ToString());
        errors[0].GetProperty("message").GetString().Should().Be("Access denied by authorization policy.");
    }

    // With auth off every caller is a (non-strict) link caller, so the login gate's root-field
    // rule does not run and the read funnel is what refuses an aggregate or a pivot of a link
    // object. Both built their query as a Standard read, so LinkRead.TryScope scoped them by the
    // token and ran them, without the exact re-check: a case variant of the token counted the row.
    [Theory]
    [InlineData("aggregate", "invoice_linkAggregate(filter: { token: { _eq: \"TOK\" } }) { _count }")]
    [InlineData("pivot", "invoice_linkPivot(rowKeys: [deleted_at], pivotColumn: number, valueColumn: id, aggregate: count, filter: { token: { _eq: \"TOK\" } })")]
    public async Task AuthOff_LinkCaller_IsRefusedAnAggregateOrPivotOfALinkObject(string because, string field)
    {
        await using var app = await StartAsync(_dbPath, _bucketDir, _spaDir, _logs, linkOptions: null, disableAuth: true);
        var variant = Token.ToUpperInvariant();

        using var reply = await PostAsync("{ " + field.Replace("TOK", variant) + " }", client: app.GetTestClient());
        var body = await reply.Content.ReadAsStringAsync();

        var json = JsonDocument.Parse(body).RootElement;
        json.TryGetProperty("errors", out var errors).Should().BeTrue($"{because}: {body}");
        errors[0].GetProperty("message").GetString().Should().Be(LinkRead.RefusedMessage, body);
    }

    [Fact]
    public async Task Anonymous_MayHoldUpToFourLookups()
    {
        var query = string.Concat("{ ", string.Join(" ",
            Enumerable.Range(0, 4).Select(i => $$"""a{{i}}: invoice_link(filter: { token: { _eq: "{{Token}}" } }) { total }""")), " }");

        using var reply = await PostAsync(query);

        reply.StatusCode.Should().Be(HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(Token)]
    [InlineData("TOK_A1B2C3D4E5F6G7H8I9J0K1L2M3N4O5P6")]
    public async Task Anonymous_AnEmptyWindowReportsNoTotal(string value)
    {
        // limit: 0 returns no row, so no value was checked exactly; the database's count of a case
        // variant must not confirm it.
        using var reply = await PostAsync($$"""{ invoice_link(filter: { token: { _eq: "{{value}}" } }, limit: 0) { total } }""");

        reply.StatusCode.Should().Be(HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
        (await JsonAsync(reply)).GetProperty("data").GetProperty("invoice_link").GetProperty("total").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task Anonymous_ReadsNothing_OfASoftDeletedRow()
    {
        using var read = await PostAsync($$"""{ invoice_link(filter: { token: { _eq: "{{DeletedToken}}" } }) { data { number } } }""");
        using var file = await PostAsync(FileDownload($"""link: "{DeletedToken}", id: "30" """));

        read.StatusCode.Should().Be(HttpStatusCode.OK, await read.Content.ReadAsStringAsync());
        Rows(await JsonAsync(read), "invoice_link").Should().BeEmpty("soft-delete still narrows a link read");
        file.StatusCode.Should().Be(HttpStatusCode.OK, await file.Content.ReadAsStringAsync());
        (await JsonAsync(file)).GetProperty("data").GetProperty("_fileDownload").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2::/64")]
    public void RateLimit_KeysIPv6ByItsSlash64(string address, string partition)
        => LinkRateLimiter.PartitionOf(IPAddress.Parse(address)).Should().Be(partition);

    // ---- files -------------------------------------------------------------------------------

    [Fact]
    public async Task Anonymous_DownloadsAFileTheViewExposes_ByTokenAndId()
    {
        using var reply = await PostAsync(FileDownload($"""link: "{Token}", id: "11" """));

        reply.StatusCode.Should().Be(HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
        var file = (await JsonAsync(reply)).GetProperty("data").GetProperty("_fileDownload");
        file.GetProperty("fileKey").GetString().Should().Be("acme/b.pdf");
        file.GetProperty("originalName").GetString().Should().Be("b.pdf");
    }

    [Theory]
    [InlineData("INLINE")]
    [InlineData("ATTACHMENT")]
    public async Task Anonymous_IsGivenAnAddressToOpen_WithAFilesTokenAndId(string disposition)
    {
        using var reply = await PostAsync(FileDownload($"""link: "{Token}", id: "11", disposition: {disposition} """, fields: "accessUrl"));

        (await JsonAsync(reply)).GetProperty("data").GetProperty("_fileDownload").GetProperty("accessUrl").GetString()
            .Should().StartWith("/_blob?s=");
    }

    [Theory]
    [InlineData(WrongToken, "11")]
    [InlineData("TOK_A1B2C3D4E5F6G7H8I9J0K1L2M3N4O5P6", "11")]
    [InlineData(Token, "20")] // another invoice's file: the token does not read its row
    [InlineData(OtherToken, "11")]
    public async Task Anonymous_DownloadsNothing_WithoutTheExactTokenOfThatRow(string token, string id)
    {
        using var reply = await PostAsync(FileDownload($"""link: "{token}", id: "{id}" """));

        reply.StatusCode.Should().Be(HttpStatusCode.OK, await reply.Content.ReadAsStringAsync());
        (await JsonAsync(reply)).GetProperty("data").GetProperty("_fileDownload").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Theory]
    [InlineData("main.invoice_link_files.attachment { read-requires: files.view }")]
    [InlineData("main.invoice_link_files { policy-actions: read; policy-read-deny: attachment; deny-mode: null }")]
    public async Task Anonymous_DownloadsNothing_FromAFileColumnTheReadPolicyMasks(string rule)
    {
        await using var app = await StartAsync(_dbPath, _bucketDir, _spaDir, _logs, linkOptions: null, new[] { rule });
        var client = app.GetTestClient();

        using var read = await PostAsync(
            $$"""{ invoice_link_files(filter: { token: { _eq: "{{Token}}" } }) { data { id attachment } } }""", client: client);
        var rows = Rows(await JsonAsync(read), "invoice_link_files").ToList();
        rows.Should().HaveCount(2, "the link still reads its rows");
        rows.Should().OnlyContain(r => r.GetProperty("attachment").ValueKind == JsonValueKind.Null);
        foreach (var disposition in new[] { "null", "INLINE", "ATTACHMENT" })
        {
            using var file = await PostAsync(FileDownload($"""link: "{Token}", id: "11", disposition: {disposition} """), client: client);
            file.StatusCode.Should().Be(HttpStatusCode.OK, await file.Content.ReadAsStringAsync());
            (await JsonAsync(file)).GetProperty("data").GetProperty("_fileDownload").ValueKind.Should().Be(JsonValueKind.Null);
        }
    }

    public static IEnumerable<object[]> RefusedDownloads() => new[]
    {
        new object[] { "a token naming two files and no id", FileDownload($"""link: "{Token}" """) },
        new object[] { "a short token", FileDownload($"""link: "{Token[..31]}", id: "10" """) },
        new object[] { "a primary key instead of the token", FileDownload("""recordId: "10" """) },
        new object[] { "the token and a primary key", FileDownload($"""link: "{Token}", recordId: "10" """) },
        new object[] { "a column that is not a file", FileDownload($"""link: "{Token}", id: "10" """, column: "note") },
        new object[] { "a column the view does not have", FileDownload($"""link: "{Token}", id: "10" """, column: "secret_note") },
        new object[] { "the tenant table", FileDownload("""recordId: "1" """, table: "invoices", column: "number") },
    };

    [Theory]
    [MemberData(nameof(RefusedDownloads))]
    public async Task Anonymous_IsAnswered401_ForADownloadThatIsNotALinkDownload(string because, string query)
    {
        using var reply = await PostAsync(query);
        var body = await reply.Content.ReadAsStringAsync();

        reply.StatusCode.Should().Be(HttpStatusCode.Unauthorized, because + ": " + body);
        body.Should().NotContain(".pdf").And.NotContain(Token[..20]);
    }

    private static string FileDownload(string args, string table = "invoice_link_files", string column = "attachment", string fields = "fileKey originalName")
        => $$"""{ _fileDownload(table: "{{table}}", column: "{{column}}", {{args}}) { {{fields}} } }""";

    // ---- the login gate and link pages ---------------------------------------------------------

    [Fact]
    public async Task LinkPath_ServesTheSpaShellAnonymously_ForGetAndHead_Only()
    {
        using var get = await SendAsync(HttpMethod.Get, $"/i/{Token}", accept: "text/html");
        get.StatusCode.Should().Be(HttpStatusCode.OK);
        (await get.Content.ReadAsStringAsync()).Should().Contain("spa-shell");
        get.Headers.CacheControl!.NoStore.Should().BeTrue();
        get.Headers.GetValues("Referrer-Policy").Should().Equal("no-referrer");

        using var head = await SendAsync(HttpMethod.Head, $"/i/{Token}", accept: "text/html");
        head.StatusCode.Should().Be(HttpStatusCode.OK);

        using var post = await SendAsync(HttpMethod.Post, $"/i/{Token}", accept: "text/html");
        post.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "a link path lets through GET and HEAD only");

        using var elsewhere = await SendAsync(HttpMethod.Get, "/invoices", accept: "text/html");
        elsewhere.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "control: every other route keeps the gate");
    }

    [Fact]
    public async Task LinkPath_NeverOpensTheApiForOtherMethods()
    {
        using var get = await SendAsync(HttpMethod.Get, "/graphql", accept: "application/json");
        get.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var formPost = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = new StringContent("query={invoices{data{number}}}", Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        using var form = await _app.GetTestClient().SendAsync(formPost);
        form.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ---- the token is never logged -------------------------------------------------------------

    [Fact]
    public async Task TheToken_IsNeverLogged_HoweverTheRequestEnds()
    {
        _logs.Clear();
        (await PostAsync($$"""{ invoice_link(filter: { token: { _eq: "{{Token}}" } }) { data { number } } }""")).Dispose();
        (await PostAsync($$"""{ invoice_link(filter: { token: { _eq: "{{WrongToken}}" } }) { data { number } } }""")).Dispose();
        (await PostAsync($$"""{ invoice_link(filter: { token: { _in: ["{{Token}}"] } }) { data { number } } }""")).Dispose();
        (await PostAsync($$"""{ invoices(filter: { token: { _eq: "{{Token}}" } }) { data { number } } }""")).Dispose();
        (await PostAsync($$"""{ invoice_link(filter: { token: { _eq: {{Token}} } }) { data { number } } }""")).Dispose(); // a syntax error
        (await PostAsync(FileDownload($"""link: "{Token}" """))).Dispose();
        (await PostAsync(FileDownload($"""link: "{Token}", id: "11" """))).Dispose();

        _logs.Messages.Should().NotBeEmpty("the capture sees the host's logs at Trace");
        var token = Token[..20];
        var wrong = WrongToken[..20];
        _logs.Messages.Should().NotContain(m => m.Contains(token, StringComparison.OrdinalIgnoreCase));
        _logs.Messages.Should().NotContain(m => m.Contains(wrong, StringComparison.OrdinalIgnoreCase));
    }

    // ---- rate limiting -----------------------------------------------------------------------

    [Fact]
    public async Task LinkRequests_AreRateLimitedPerAddress()
    {
        await using var app = await StartAsync(_dbPath, _bucketDir, _spaDir, new LogCapture(),
            new BifrostLinkOptions { PermitLimit = 3, Window = TimeSpan.FromHours(1) });
        var query = $$"""{ invoice_link(filter: { token: { _eq: "{{WrongToken}}" } }) { data { number } } }""";

        for (var i = 0; i < 3; i++)
        {
            using var allowed = await PostAsync(query, client: app.GetTestClient());
            allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        using var limited = await PostAsync(query, client: app.GetTestClient());

        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter.Should().NotBeNull();
        (limited.Headers.CacheControl?.NoStore).Should().BeTrue("every answer to a link caller stays out of caches");
        limited.Headers.TryGetValues("Referrer-Policy", out var referrer).Should().BeTrue();
        referrer.Should().Equal("no-referrer");

        // A signed-in caller is not a link request and is not counted.
        using var signedIn = await PostAsync("{ invoices { data { number } } }", bearer: BearerToken("acme"), client: app.GetTestClient());
        signedIn.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ---- link-paths and the endpoint -----------------------------------------------------------

    [Theory]
    [InlineData("/graphql/", "/graphql/")]
    [InlineData("/i/, /GraphQL/", "/GraphQL/")]
    [InlineData("/graphql/i/", "/graphql/i/")]
    public async Task LinkPath_UnderTheEndpointItself_IsRefusedAtLoad(string linkPaths, string named)
    {
        var load = () => LoadAsync(linkPaths);

        (await load.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain(
            $":root [link-paths]: '{named}' is the GraphQL endpoint '/graphql' or a path under it, which a link page never opens; name the pages' own prefix, as in '/i/'.");
    }

    [Theory]
    [InlineData("/graphql-pages/")]
    [InlineData("/graph/")]
    public async Task LinkPath_BesideTheEndpoint_Loads(string linkPaths)
    {
        var load = () => LoadAsync(linkPaths);

        await load.Should().NotThrowAsync();
    }

    private async Task LoadAsync(string linkPaths)
    {
        await using var app = await StartAsync(_dbPath, _bucketDir, _spaDir, new LogCapture(), linkOptions: null,
            new[] { $":root {{ link-paths: {linkPaths} }}" });
        await app.Services.GetRequiredService<PathCache<Inputs>>().GetValueAsync("/graphql");
    }

    // ---- plumbing ----------------------------------------------------------------------------

    private static async Task<WebApplication> StartAsync(string dbPath, string bucketDir, string spaDir, LogCapture logs,
        BifrostLinkOptions? linkOptions, IEnumerable<string>? moreMetadata = null, bool disableAuth = false)
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        var metadata = new[]
        {
            ":root { link-paths: /i/ }",
            "main.invoices { tenant-filter: tenant_id }",
            "main.invoice_link { link-read: token; soft-delete: deleted_at }",
            "main.invoice_link_files { link-read: token; soft-delete: deleted_at }",
            $"main.invoice_link_files.attachment {{ storage: `provider:local;bucket:{bucketDir}` }}",
        }.Concat(moreMetadata ?? Array.Empty<string>()).ToArray();
        var values = new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = disableAuth ? "true" : "false",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Playground"] = "/graphiql",
            ["JwtSettings:Bearer:Issuer"] = Issuer,
            ["JwtSettings:Bearer:Audience"] = Audience,
            ["JwtSettings:Bearer:SigningKey"] = SigningKey,
        };
        for (var i = 0; i < metadata.Length; i++)
            values[$"Bifrost:Metadata:{i}"] = metadata[i];
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var builder = WebApplication.CreateBuilder();
        builder.Environment.EnvironmentName = Environments.Production;
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Logging.AddProvider(logs);
        if (linkOptions is not null)
            builder.Services.AddSingleton(linkOptions);
        builder.Services.AddBifrostQL(o => o
            .BindConfiguration(config.GetSection("Bifrost"))
            .BindJwtSettings(config.GetSection("JwtSettings"))
            .BindConnectionString($"Data Source={dbPath}")
            .BindProvider("sqlite"));
        var app = builder.Build();
        app.UseBifrostQL();
        app.UseBifrostSpa(o => o.AssetDirectory = spaDir);
        await app.StartAsync();
        return app;
    }

    private static string BearerToken(string tenant, string? role = null)
        => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Claims = role is null
                ? new Dictionary<string, object> { ["sub"] = $"user-{tenant}", ["bifrost:tenant"] = tenant }
                : new Dictionary<string, object> { ["sub"] = $"user-{tenant}", ["bifrost:tenant"] = tenant, ["role"] = role },
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256),
        });

    private Task<HttpResponseMessage> PostAsync(string query, object? variables = null, string? bearer = null, HttpClient? client = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = JsonContent.Create(new { query, variables }),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return (client ?? _app.GetTestClient()).SendAsync(request);
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string accept)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        return _app.GetTestClient().SendAsync(request);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage reply)
        => JsonDocument.Parse(await reply.Content.ReadAsStringAsync()).RootElement.Clone();

    private static IEnumerable<JsonElement> Rows(JsonElement json, string field)
        => json.GetProperty("data").GetProperty(field).GetProperty("data").EnumerateArray().ToList();

    private async Task ExecAsync(string sql)
    {
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Every log line the host writes, message and exception text, at every level.</summary>
    private sealed class LogCapture : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public IReadOnlyCollection<string> Messages => _messages.ToArray();
        public void Clear() => _messages.Clear();
        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void Dispose() { }

        private sealed class Logger(LogCapture owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
                => owner._messages.Enqueue($"{category}: {formatter(state, exception)} {exception}");
        }
    }
}
