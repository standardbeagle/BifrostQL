using System.Data.Common;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Storage;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit.Abstractions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A caller in one account who knows the storage key of another account's file must not be able to
/// reach that file by writing the key into a file column of their own row, by any write route; and
/// what writes references honestly still may.
/// </summary>
public sealed class FilePointerForgeryTests
{
    private const string Sqlite = "sqlite";
    private const string Postgres = "postgres";
    private const string SqlServer = "sqlserver";
    private static readonly byte[] Secret = Encoding.UTF8.GetBytes("globex only");
    private readonly ITestOutputHelper _output;

    public FilePointerForgeryTests(ITestOutputHelper output) => _output = output;

    /// <summary>Each write route, as a mutation with the forged pointer in <c>$p</c>. It writes doc 1, or inserts one titled 'forged'.</summary>
    private static readonly Dictionary<string, string> Routes = new()
    {
        ["insert"] = "mutation($p: String) { docs(insert: { folder_id: 1, title: \"forged\", file: $p }) }",
        ["update"] = "mutation($p: String) { docs(update: { id: 1, title: \"forged\", file: $p }) }",
        ["upsert, new row"] = "mutation($p: String) { docs(upsert: { id: 50, folder_id: 1, title: \"forged\", file: $p }) }",
        ["upsert, existing row"] = "mutation($p: String) { docs(upsert: { id: 1, folder_id: 1, title: \"forged\", file: $p }) }",
        ["updateWhere"] = "mutation($p: String) { docs(updateWhere: { set: { title: \"forged\", file: $p }, where: { id: { _eq: 1 } } }) }",
        ["save, new row"] = "mutation($p: String) { docs(save: { folder_id: 1, title: \"forged\", file: $p }) }",
        ["save, existing row"] = "mutation($p: String) { docs(save: { id: 1, title: \"forged\", file: $p }) }",
        ["save, child row"] = "mutation($p: String) { folders(save: { id: 1, name: \"A\", docs: [{ title: \"forged\", file: $p }] }) }",
        ["sync, child row"] = "mutation($p: String) { folders(sync: { id: 1, name: \"A\", docs: [{ title: \"forged\", file: $p }] }) }",
        ["batch insert"] = "mutation($p: String) { docs_batch(actions: [{ insert: { folder_id: 1, title: \"forged\", file: $p } }]) }",
        ["batch update"] = "mutation($p: String) { docs_batch(actions: [{ update: { id: 1, title: \"forged\", file: $p } }]) }",
        ["batch upsert"] = "mutation($p: String) { docs_batch(actions: [{ upsert: { id: 50, folder_id: 1, title: \"forged\", file: $p } }]) }",
        ["bulk batch insert"] = "mutation($p: String) { docs_batch(actions: [" + string.Join(", ", Enumerable.Range(0, 80)
            .Select(i => "{ insert: { folder_id: 1, title: \"" + (i == 0 ? "forged" : "n" + i) + "\", file: $p } }")) + "]) }",
        ["bulk batch update"] = "mutation($p: String) { docs_batch(actions: [{ update: { id: 1, title: \"forged\", file: $p } }, " +
            string.Join(", ", Enumerable.Range(3, 79).Select(i => "{ update: { id: " + i + ", title: \"n\" } }")) + "]) }",
        ["delta insert"] = "mutation($p: String) { docs(delta: { inserted: [{ folder_id: 1, title: \"forged\", file: $p }] }) }",
        ["delta update"] = "mutation($p: String) { docs(delta: { updated: [{ id: 1, title: \"forged\", file: $p }] }) }",
    };

    public static IEnumerable<object[]> Cases()
        => from engine in new[] { Sqlite, Postgres, SqlServer }
           from route in Routes.Keys.Concat(new[] { "adapter insert", "adapter update" })
           select new object[] { engine, route };

    [SkippableTheory]
    [MemberData(nameof(Cases))]
    public async Task AnotherAccountsFile_IsNotReachedThroughAWrittenPointer(string engine, string route)
    {
        await using var host = await Host.StartAsync(engine);
        // The other account stores its file, and the caller has learned its key.
        var upload = await host.PostAsync(
            "mutation($f: Upload!) { _fileUpload(table: \"docs\", column: \"file\", recordId: \"2\", file: $f, filename: \"s.txt\", contentType: \"text/plain\") { fileKey } }",
            "globex", new { f = Convert.ToBase64String(Secret) });
        var key = upload.RootElement.GetProperty("data").GetProperty("_fileUpload").GetProperty("fileKey").GetString()!;
        (await host.BlobAsync(2, "globex")).Should().Equal(Secret, "the owner reads it");
        (await host.BlobAsync(2, "acme")).Should().BeNull("the caller may not");
        var pointer = new FileMetadata { FileKey = key, Size = Secret.Length }.ToJson();

        var answer = route.StartsWith("adapter", StringComparison.Ordinal)
            ? await host.IntentAsync(route == "adapter insert", pointer)
            : (await host.PostAsync(Routes[route], "acme", new { p = pointer })).RootElement.GetRawText();

        var reached = new List<string>();
        var row = (await host.RowsAsync("SELECT id, \"file\" FROM docs WHERE title = 'forged'")).SingleOrDefault();
        if (row is not null && row["file"] is not null)
        {
            var id = int.Parse(row["id"]!, CultureInfo.InvariantCulture);
            reached.Add("pointer stored");
            var download = (await host.PostAsync(
                $"{{ _fileDownload(table: \"docs\", column: \"file\", recordId: \"{id}\") {{ fileKey accessUrl }} }}", "acme")).RootElement.GetRawText();
            if (download.Contains(key, StringComparison.Ordinal)) reached.Add("_fileDownload gives its access URL");
            if ((await host.BlobAsync(id, "acme"))?.SequenceEqual(Secret) == true) reached.Add("/_blob serves its bytes");
            await host.PostAsync($"mutation {{ _fileDelete(table: \"docs\", column: \"file\", recordId: \"{id}\") }}", "acme");
        }
        if (!(await host.BlobAsync(2, "globex") ?? Array.Empty<byte>()).SequenceEqual(Secret)) reached.Add("_fileDelete destroyed it");
        _output.WriteLine($"RESULT {engine} | {route} | {string.Join("; ", reached)} | {answer[..Math.Min(answer.Length, 200)]}");

        reached.Should().BeEmpty();
        answer.Should().Contain(FileStorageErrors.FileReferenceNotAllowedCode);
    }

    public static TheoryData<string> Engines => new() { Sqlite, Postgres, SqlServer };

    private const string Insert = "mutation($f: String) { docs(insert: { folder_id: 1, title: \"new\", file: $f }) }";

    /// <summary>A grid or form saves the row it read, its file reference included.</summary>
    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task TheReferenceARowHolds_MayBeSentBackOnThatRow_ByEveryKeyedRoute(string engine)
    {
        await using var host = await Host.StartAsync(engine);
        await host.UploadAsync(1, "acme");
        var pointer = await host.FileAsync(1);

        foreach (var route in new[] { "update", "upsert, existing row", "save, existing row", "batch update", "bulk batch update", "delta update" })
        {
            Ok(await host.PostAsync(Routes[route], "acme", new { p = pointer }));
            (await host.FileAsync(1)).Should().Be(pointer, route);
        }
        (await host.IntentAsync(insert: false, pointer!)).Should().StartWith("value");
        Ok(await host.PostAsync(
            "mutation($p: String) { folders(sync: { id: 1, name: \"A\", docs: [{ id: 1, title: \"forged\", file: $p }] }) }", "acme", new { p = pointer }));
        (await host.BlobAsync(1, "acme")).Should().Equal(Secret);
        (await host.RowsAsync("SELECT title FROM docs WHERE id = 1")).Single()["title"].Should().Be("forged");
    }

    /// <summary>
    /// A large batch on a table nothing else keeps off the set-based path, which judges its rows
    /// before it has a connection to read the stored one with. (A tenant table with a foreign key
    /// always runs row by row.)
    /// </summary>
    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task ALargeBatch_TakesBackTheReferenceARowHolds_AndNoOther(string engine)
    {
        await using var host = await Host.StartAsync(engine);
        Ok(await host.PostAsync(
            "mutation($f: Upload!) { _fileUpload(table: \"loose\", column: \"file\", recordId: \"1\", file: $f) { fileKey } }",
            "acme", new { f = Convert.ToBase64String(Secret) }));
        var pointer = (await host.RowsAsync("SELECT \"file\" FROM loose WHERE id = 1")).Single()["file"];
        string Batch(string first) => "mutation($p: String) { loose_batch(actions: [" + first + ", " +
            string.Join(", ", Enumerable.Range(100, 79).Select(i => $"{{ insert: {{ id: {i}, title: \"n\" }} }}")) + "]) }";

        Refused(await host.PostAsync(Batch("{ update: { id: 2, title: \"t\", file: $p } }"), "acme", new { p = pointer }));
        Refused(await host.PostAsync(Batch("{ insert: { id: 3, title: \"t\", file: $p } }"), "acme", new { p = pointer }));
        Ok(await host.PostAsync(Batch("{ update: { id: 1, title: \"saved\", file: $p } }"), "acme", new { p = pointer }));

        (await host.RowsAsync("SELECT title, \"file\" FROM loose WHERE title <> 'n' ORDER BY id")).Select(r => (r["title"], r["file"]))
            .Should().Equal(("saved", pointer), ("b", null));
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task ARespelledReference_IsTheSame_AndLeavesTheStoredTextAlone(string engine)
    {
        await using var host = await Host.StartAsync(engine);
        await host.UploadAsync(1, "acme");
        var pointer = (await host.FileAsync(1))!;
        var reversed = "{ " + string.Join(", ", JsonDocument.Parse(pointer).RootElement.EnumerateObject().Reverse().Select(p => p.ToString())) + " }";

        Ok(await host.PostAsync(Routes["update"], "acme", new { p = reversed }));

        (await host.FileAsync(1)).Should().Be(pointer);
        // The same object under another description is another value, and the column is the server's to write.
        Refused(await host.PostAsync(Routes["update"], "acme", new { p = pointer.Replace("text/plain", "text/html") }));
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task AReferenceFromAnotherRowOfTheSameAccount_OrOneTheRowNoLongerHolds_IsRefused(string engine)
    {
        await using var host = await Host.StartAsync(engine);
        await host.UploadAsync(1, "acme");
        var first = await host.FileAsync(1);
        Refused(await host.PostAsync(Insert, "acme", new { f = first }));
        Refused(await host.PostAsync(Routes["update"].Replace("id: 1", "id: 3"), "acme", new { p = first }));
        // A missing row and another account's row answer alike.
        Refused(await host.PostAsync(Routes["update"].Replace("id: 1", "id: 999"), "acme", new { p = first }));
        Refused(await host.PostAsync(Routes["update"].Replace("id: 1", "id: 2"), "acme", new { p = first }));

        await host.UploadAsync(1, "acme");
        Refused(await host.PostAsync(Routes["update"], "acme", new { p = first }));
    }

    public static IEnumerable<object[]> ReadRules()
        => from engine in new[] { Sqlite, Postgres, SqlServer }
           from rule in new[]
           {
               "docs { policy-actions: read,create,update; policy-read-deny: file; policy-read-deny-roles: clerk }",
               "docs { policy-actions: read,create,update; policy-read-deny: file; policy-read-deny-roles: clerk; deny-mode: null }",
               "docs { policy-actions: read,create,update }|docs.file { read-requires: reader }",
               "docs { policy-actions: read[reader],create,update }",
           }
           select new object[] { engine, rule };

    /// <summary>
    /// Accepting the value a row holds tells the sender what it holds, so only a caller who may read
    /// the column is told: for any other the right value and a wrong one get one answer.
    /// </summary>
    [SkippableTheory]
    [MemberData(nameof(ReadRules))]
    public async Task ACallerWhoMayNotReadTheColumn_IsNotToldWhetherAReferenceIsTheStoredOne(string engine, string rule)
    {
        await using var host = await Host.StartAsync(engine, rule.Split('|'));
        await host.ExecAsync($"UPDATE docs SET \"file\" = '{Stored}' WHERE id = 1");

        foreach (var route in new[] { "update", "upsert, existing row", "batch update" })
        {
            var exact = await host.PostAsync(Routes[route], "acme", new { p = Stored }, role: "clerk");
            var wrong = await host.PostAsync(Routes[route], "acme", new { p = Stored.Replace("1.txt", "2.txt") }, role: "clerk");
            Refused(exact);
            exact.RootElement.GetRawText().Should().Be(wrong.RootElement.GetRawText(), route);
        }
        (await host.RowsAsync("SELECT title FROM docs WHERE id = 1")).Single()["title"].Should().Be("mine");

        Ok(await host.PostAsync(Routes["update"], "acme", new { p = Stored }, role: "reader"));
        (await host.FileAsync(1)).Should().Be(Stored);
        Ok(await host.PostAsync(Routes["update"], "acme", new { p = (string?)null }, role: "clerk"));
        (await host.FileAsync(1)).Should().BeNull();
    }

    private const string Stored = """{"FileKey":"docs/file/1.txt","Size":3}""";

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task AStoredValueThatIsNoReference_IsComparedAsText(string engine)
    {
        await using var host = await Host.StartAsync(engine);
        foreach (var malformed in new[] { "", "{", "not json", """{"FileKey":"a","FileKey":"b"}""" })
        {
            await host.ExecAsync($"UPDATE docs SET \"file\" = '{malformed}' WHERE id = 1");
            Refused(await host.PostAsync(Routes["update"], "acme", new { p = Stored }));
            Ok(await host.PostAsync(Routes["update"], "acme", new { p = malformed }));
            (await host.FileAsync(1)).Should().Be(malformed);
        }
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task AFileColumn_MayBeCleared_OrLeftOut(string engine)
    {
        await using var host = await Host.StartAsync(engine);
        foreach (var route in new[] { "update", "updateWhere", "batch update", "save, existing row" })
        {
            await host.UploadAsync(1, "acme");
            Ok(await host.PostAsync(Routes[route], "acme", new { p = (string?)null }));
            (await host.FileAsync(1)).Should().BeNull(route);
        }
        Ok(await host.PostAsync(Insert, "acme", new { f = (string?)null }));
        Ok(await host.PostAsync("mutation { docs(insert: { folder_id: 1, title: \"plain\" }) }", "acme"));
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task AStaleSave_AnswersItsConflict_NotTheFile(string engine)
    {
        await using var host = await Host.StartAsync(engine, "docs { concurrency-token: version }");
        var upload = "mutation($f: Upload!) { _fileUpload(table: \"docs\", column: \"file\", recordId: \"1\", file: $f, concurrencyToken: \"VERSION\") { fileKey } }";
        var content = new { f = Convert.ToBase64String(Secret) };
        Ok(await host.PostAsync(upload.Replace("VERSION", "1"), "acme", content));
        var read = await host.FileAsync(1);
        Ok(await host.PostAsync(upload.Replace("VERSION", "2"), "acme", content));
        var current = await host.FileAsync(1);

        const string update = "mutation($p: String, $v: Int) { docs(update: { id: 1, title: \"t\", version: $v, file: $p }) }";
        Refused(await host.PostAsync(update, "acme", new { p = read, v = 2 }), BifrostExecutionError.ConflictCode);
        Refused(await host.PostAsync(update, "acme", new { p = read, v = 3 }));
        Ok(await host.PostAsync(update, "acme", new { p = current, v = 3 }));
    }

    /// <summary>
    /// A table's storage says where its files go; only a column's own tag makes text in it a file
    /// reference. SQL Server stores U+0113 in a varchar column as "e", so no check of the text the
    /// caller sent could tell.
    /// </summary>
    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task UnderATablesStorage_TextInAnUntaggedColumn_IsTextToEveryReader(string engine)
    {
        await using var host = await Host.StartAsync(engine, "docs { storage: `bucket:BUCKET;provider:local` }");
        await host.UploadAsync(2, "globex");
        var pointer = (await host.FileAsync(2))!;

        foreach (var text in new[] { pointer.Replace("FileKey", "FileK\u0113y"), pointer, "function getFileKey() { return id; }" })
        {
            Ok(await host.PostAsync("mutation($t: String!) { docs(update: { id: 1, title: $t }) }", "acme", new { t = text }));
            var answers = new[]
            {
                await host.PostAsync("{ _fileDownload(table: \"docs\", column: \"title\", recordId: \"1\") { fileKey accessUrl } }", "acme"),
                await host.PostAsync("mutation { _fileDelete(table: \"docs\", column: \"title\", recordId: \"1\") }", "acme"),
            };
            _output.WriteLine($"RESULT {engine} | {(await host.RowsAsync("SELECT title FROM docs WHERE id = 1")).Single()["title"]} | {string.Join(" | ", answers.Select(a => a.RootElement.GetRawText()))}" +
                $" | owner still has it: {await host.BlobAsync(2, "globex") is not null}");
            answers.Should().OnlyContain(a => a.RootElement.GetRawText().Contains("is not configured for file storage"));
            (await host.BlobAsync(1, "acme", "title")).Should().BeNull();
            (await host.BlobAsync(2, "globex")).Should().Equal(Secret);
        }
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task AColumnThatTakesCallerReferences_StoresThem(string engine)
    {
        await using var host = await Host.StartAsync(engine, "docs.file { file-pointer-input: caller }");
        await host.UploadAsync(1, "acme");
        var pointer = await host.FileAsync(1);

        Ok(await host.PostAsync(Insert, "acme", new { f = pointer }));

        (await host.RowsAsync("SELECT \"file\" FROM docs WHERE title = 'new'")).Single()["file"].Should().Be(pointer);
    }

    /// <summary>Host code that stored a file itself hands the pipeline the metadata it got back.</summary>
    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task HostCode_WritesAFileItStored_AsItsMetadata(string engine)
    {
        await using var host = await Host.StartAsync(engine);
        var made = new FileMetadata { FileKey = "docs/file/made-by-the-host.txt", Size = 1 };

        (await host.IntentAsync(insert: true, made)).Should().StartWith("value");

        (await host.RowsAsync("SELECT \"file\" FROM docs WHERE title = 'forged'")).Single()["file"].Should().Be(made.ToJson());
    }

    private static void Ok(JsonDocument answer)
        => answer.RootElement.TryGetProperty("errors", out _).Should().BeFalse(answer.RootElement.GetRawText());

    private static void Refused(JsonDocument answer, string code = FileStorageErrors.FileReferenceNotAllowedCode)
        => answer.RootElement.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString()
            .Should().Be(code, answer.RootElement.GetRawText());

    private sealed class Host : IAsyncDisposable
    {
        private readonly TestDatabase? _database;
        private readonly string? _sqlitePath;
        private readonly string _bucket = Directory.CreateTempSubdirectory("bifrost-pointer-").FullName;
        private readonly Func<DbConnection> _connect;
        private IHost _host = null!;
        private HttpClient _client = null!;

        private Host(TestDatabase? database, string? sqlitePath, Func<DbConnection> connect)
            => (_database, _sqlitePath, _connect) = (database, sqlitePath, connect);

        public static async Task<Host> StartAsync(string engine, params string[] metadata)
        {
            Host host;
            string connectionString;
            if (engine == Postgres)
            {
                Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
                var database = await TestDatabases.CreateAsync(TestEngine.Postgres, "file_pointer");
                connectionString = database.ConnectionString;
                DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
                host = new Host(database, null, database.CreateConnection);
            }
            else if (engine == SqlServer)
            {
                Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
                var database = await TestDatabases.CreateAsync(TestEngine.SqlServer, "file_pointer");
                connectionString = database.ConnectionString;
                DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
                host = new Host(database, null, database.CreateConnection);
            }
            else
            {
                var path = Path.Combine(Path.GetTempPath(), $"bifrost-pointer-{Guid.NewGuid():N}.db");
                connectionString = $"Data Source={path};Foreign Keys=True";
                DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
                host = new Host(null, path, () => new SqliteConnection(connectionString));
            }
            var id = engine switch
            {
                Postgres => "int GENERATED BY DEFAULT AS IDENTITY (START WITH 100) PRIMARY KEY",
                SqlServer => "int IDENTITY (100, 1) PRIMARY KEY",
                _ => "INTEGER PRIMARY KEY",
            };
            var text = engine == SqlServer ? "varchar(800)" : "text";
            var explicitIds = (string table, string state) => engine == SqlServer ? $"SET IDENTITY_INSERT {table} {state};" : "";
            await host.ExecAsync($"""
                CREATE TABLE folders (id {id}, account_id varchar(40) NOT NULL, name {text} NOT NULL);
                CREATE TABLE docs (id {id}, account_id varchar(40) NOT NULL, folder_id int NOT NULL REFERENCES folders (id), title {text} NOT NULL, "file" {text} NULL, version int NOT NULL DEFAULT 1);
                {explicitIds("folders", "ON")}
                INSERT INTO folders (id, account_id, name) VALUES (1, 'acme', 'A'), (2, 'globex', 'G');
                {explicitIds("folders", "OFF")} {explicitIds("docs", "ON")}
                CREATE TABLE loose (id int PRIMARY KEY, title {text} NOT NULL, "file" {text} NULL);
                INSERT INTO loose (id, title) VALUES (1, 'a'), (2, 'b');
                INSERT INTO docs (id, account_id, folder_id, title) VALUES (1, 'acme', 1, 'mine'), (2, 'globex', 2, 'theirs'), (3, 'acme', 1, 'other');
                {explicitIds("docs", "OFF")}
                """);
            await host.StartServerAsync(engine, connectionString, metadata);
            return host;
        }

        private async Task StartServerAsync(string engine, string connectionString, string[] metadata)
        {
            var schema = engine switch { Postgres => "public", SqlServer => "dbo", _ => "main" };
            var settings = new Dictionary<string, string?>
            {
                ["Bifrost:DisableAuth"] = "true",
                ["Bifrost:Path"] = "/graphql",
                ["Bifrost:Metadata:0"] = $":root {{ storage: `bucket:{_bucket};provider:local` }}",
                ["Bifrost:Metadata:1"] = $"{schema}.folders {{ tenant-filter: account_id }}",
                ["Bifrost:Metadata:2"] = $"{schema}.docs {{ tenant-filter: account_id; filtered-update: enabled }}",
                ["Bifrost:Metadata:3"] = $"{schema}.docs.file, {schema}.loose.file {{ file: document }}",
            };
            for (var i = 0; i < metadata.Length; i++)
                settings[$"Bifrost:Metadata:{i + 4}"] = $"{schema}.{metadata[i].Replace("BUCKET", _bucket)}";
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            _host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddBifrostQL(options => options
                        .BindConfiguration(config.GetSection("Bifrost")).BindConnectionString(connectionString).BindProvider(engine));
                });
                web.Configure(app =>
                {
                    app.Use((context, next) =>
                    {
                        if (context.Request.Headers.TryGetValue("X-Test-Tenant", out var tenant))
                            context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                            {
                                new Claim(ClaimTypes.NameIdentifier, "user-" + tenant),
                                new Claim(LocalAuthClaims.Tenant, tenant.ToString()),
                                new Claim(ClaimTypes.Role, context.Request.Headers["X-Test-Role"].ToString()),
                            }, "test"));
                        return next(context);
                    });
                    app.UseBifrostQL();
                    app.UseBifrostBlobs();
                });
            }).StartAsync();
            _client = _host.GetTestClient();
        }

        public async Task<JsonDocument> PostAsync(string query, string tenant, object? variables = null, string? role = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql");
            request.Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json");
            request.Headers.Add("X-Test-Tenant", tenant);
            if (role is not null) request.Headers.Add("X-Test-Role", role);
            using var response = await _client.SendAsync(request);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }

        /// <summary>A doc's file as the blob endpoint serves it, or null when it answers no file.</summary>
        public async Task<byte[]?> BlobAsync(int id, string tenant, string column = "file")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/_blob/docs/{column}?k.id={id}");
            request.Headers.Add("X-Test-Tenant", tenant);
            using var response = await _client.SendAsync(request);
            return response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync() : null;
        }

        /// <summary>The write seam the gRPC, RESP and MCP doors hand their writes to.</summary>
        public async Task<string> IntentAsync(bool insert, object pointer)
        {
            using var scope = _host.Services.CreateScope();
            var data = new Dictionary<string, object?> { ["title"] = "forged", ["file"] = pointer };
            data[insert ? "folder_id" : "id"] = 1;
            try
            {
                var result = await scope.ServiceProvider.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
                {
                    Table = "docs",
                    Action = insert ? MutationIntentAction.Insert : MutationIntentAction.Update,
                    Data = data,
                    UserContext = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["tenant_id"] = "acme", ["user_id"] = "user-acme" },
                });
                return $"value {result.Value}";
            }
            catch (BifrostExecutionError refusal)
            {
                return $"{refusal.ErrorCode}: {refusal.Message}";
            }
        }

        public async Task UploadAsync(int id, string tenant)
            => Ok(await PostAsync(
                $"mutation($f: Upload!) {{ _fileUpload(table: \"docs\", column: \"file\", recordId: \"{id}\", file: $f, contentType: \"text/plain\") {{ fileKey }} }}",
                tenant, new { f = Convert.ToBase64String(Secret) }));

        public async Task<string?> FileAsync(int id) => (await RowsAsync($"SELECT \"file\" FROM docs WHERE id = {id}")).Single()["file"];

        public async Task ExecAsync(string sql)
        {
            await using var conn = _connect();
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<List<Dictionary<string, string?>>> RowsAsync(string sql)
        {
            await using var conn = _connect();
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await using var reader = await cmd.ExecuteReaderAsync();
            var rows = new List<Dictionary<string, string?>>();
            while (await reader.ReadAsync())
                rows.Add(Enumerable.Range(0, reader.FieldCount).ToDictionary(
                    reader.GetName, i => reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)));
            return rows;
        }

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            if (_host is not null)
            {
                await _host.StopAsync();
                _host.Dispose();
            }
            Directory.Delete(_bucket, recursive: true);
            if (_database is not null)
                await _database.DisposeAsync();
            if (_sqlitePath is not null)
            {
                SqliteConnection.ClearAllPools();
                File.Delete(_sqlitePath);
            }
        }
    }
}
