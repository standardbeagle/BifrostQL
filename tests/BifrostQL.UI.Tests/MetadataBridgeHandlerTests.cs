using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Server;
using BifrostQL.Sqlite;
using BifrostQL.UI.NativeBridge;
using BifrostQL.UI.Web;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// The Metadata pane's bridge kinds (LLM spec C6) against a real host: AddBifrostQL over a SQLite
/// file, the desktop's in-memory config, a config dir of its own. Validation is the runtime's
/// (rule index plus the loader's message), saves are the bundled format written atomically under a
/// fingerprint that never holds a credential, and an apply rebinds the profiles so the next tools
/// preview is the new overlay's.
/// </summary>
public sealed class MetadataBridgeHandlerTests : IAsyncLifetime
{
    static MetadataBridgeHandlerTests()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    }

    private const string Expose = "main.Product { chat-connector: explore }";
    private const string HideCost = "main.Product.unit_cost { visibility: hidden }";

    private readonly string _dir = Directory.CreateTempSubdirectory("c6-metadata-").FullName;
    private readonly ConnectionState _state = new();
    private readonly Dictionary<string, Func<JsonElement, CancellationToken, Task<object?>>> _kinds = new();
    private WebApplication _app = null!;
    private string _connectionString = null!;

    private sealed class CapturingRegistry(Dictionary<string, Func<JsonElement, CancellationToken, Task<object?>>> kinds) : IBridgeRegistry
    {
        public void Register(string kind, Func<JsonElement, CancellationToken, Task<object?>> handler) => kinds[kind] = handler;
    }

    public async ValueTask InitializeAsync()
    {
        var file = Path.Combine(_dir, "shop.db");
        _connectionString = $"Data Source={file}";
        await using (var conn = new SqliteConnection(_connectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "CREATE TABLE Product (id INTEGER PRIMARY KEY, name TEXT NOT NULL, unit_cost REAL NOT NULL);" +
                "INSERT INTO Product (name, unit_cost) VALUES ('Lantern', 4.25);";
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        _state.VaultPath = Path.Combine(_dir, "vault.json");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BifrostQL:DisableAuth"] = "true",
            ["BifrostQL:Path"] = "/graphql",
        });
        builder.Services.AddBifrostQL(options =>
        {
            _state.Options = options;
            options.BindConnectionString(_connectionString)
                .BindConfiguration(builder.Configuration.GetSection("BifrostQL"));
        });
        _app = builder.Build();
        await _state.ActivateAsync(_app.Services, new ActiveConnection(_connectionString, BifrostDbProvider.Sqlite), profileSchema: null, CancellationToken.None);
        new MetadataBridgeHandlers(_state, _app.Services).Register(new CapturingRegistry(_kinds));
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private async Task<JsonElement> Call(string kind, object payload)
    {
        var element = JsonSerializer.SerializeToElement(payload);
        var result = await _kinds[kind](element, CancellationToken.None);
        // As the bridge writes it (camelCase), so the assertions read the wire's own names.
        return JsonSerializer.SerializeToElement(result, BridgeDispatcher.JsonOptions);
    }

    private static object Profile(string name, params string[] metadata) => new { profile = new { name, label = "Sales assistant", metadata } };

    private static string[] AggregateGroupByColumns(JsonElement preview)
    {
        var tools = preview.GetProperty("tools").EnumerateArray().ToList();
        var tool = tools.SingleOrDefault(t => t.GetProperty("name").GetString() == "aggregate_product");
        tool.ValueKind.Should().Be(JsonValueKind.Object,
            "the preview should list aggregate_product; it listed [{0}]", string.Join(", ", tools.Select(t => t.GetProperty("name").GetString())));
        return tool.GetProperty("inputSchema").GetProperty("properties").GetProperty("groupBy")
            .GetProperty("items").GetProperty("enum").EnumerateArray().Select(e => e.GetString()!).ToArray();
    }

    [Fact]
    public async Task Validate_names_the_rule_with_a_typod_key_and_carries_the_validators_message()
    {
        var result = await Call("metadata-validate", Profile("sales", Expose, "main.Product.unit_cost { visibilty: hidden }"));

        result.GetProperty("ok").GetBoolean().Should().BeFalse();
        var problems = result.GetProperty("problems").EnumerateArray().ToList();
        problems.Should().ContainSingle();
        problems[0].GetProperty("ruleIndex").GetInt32().Should().Be(1);
        var message = problems[0].GetProperty("message").GetString();
        message.Should().Contain("[visibilty]").And.Contain("unrecognized column metadata key");
    }

    [Fact]
    public async Task Validate_reports_a_rule_the_parser_refuses_with_the_parsers_own_message()
    {
        const string broken = "main.Product chat-connector: explore";
        var expected = Assert.Throws<ArgumentException>(() => new MetadataLoader(new[] { broken })).Message;

        var result = await Call("metadata-validate", Profile("sales", HideCost, broken));

        var problem = result.GetProperty("problems").EnumerateArray().Single();
        problem.GetProperty("ruleIndex").GetInt32().Should().Be(1);
        problem.GetProperty("message").GetString().Should().Be(expected);
    }

    [Fact]
    public async Task Validate_passes_a_profile_the_runtime_builds()
    {
        var result = await Call("metadata-validate", Profile("sales", Expose, HideCost));

        result.GetProperty("ok").GetBoolean().Should().BeTrue();
        result.GetProperty("problems").GetArrayLength().Should().Be(0);
    }

    // H-52: a selector the runtime matches to nothing was reported valid and saved; the rule then
    // had no effect, so a misspelled table in a tenant or soft-delete rule left its rows unscoped.
    [Theory]
    [InlineData("main.no_such_table { tenant-filter: tenant_id }", "main.no_such_table", "no table")]
    [InlineData("main.Product.no_such_col { visibility: hidden }", "main.Product.no_such_col", "no column")]
    [InlineData("nosuchschema.Product { soft-delete: deleted_at }", "nosuchschema.Product", "no table")]
    [InlineData("main.Prod* | has(tenant_id) { tenant-filter: tenant_id }", "main.Prod* | has(tenant_id)", "no table")]
    [InlineData("main { visibility: hidden }", "main", "':root'")]
    [InlineData("main.Product.id.extra { visibility: hidden }", "main.Product.id.extra", "three parts")]
    public async Task Validate_refuses_a_selector_that_matches_nothing(string rule, string selector, string why)
    {
        var result = await Call("metadata-validate", Profile("sales", Expose, rule));

        result.GetProperty("ok").GetBoolean().Should().BeFalse();
        var problem = result.GetProperty("problems").EnumerateArray().Single();
        problem.GetProperty("ruleIndex").GetInt32().Should().Be(1);
        problem.GetProperty("message").GetString().Should()
            .Contain($"Selector '{selector}' matches nothing").And.Contain(why);
    }

    [Fact]
    public async Task Validate_names_only_the_selector_of_a_list_that_matches_nothing()
    {
        var result = await Call("metadata-validate",
            Profile("sales", "main.Product, main.Prodcut { chat-connector: explore }"));

        var message = result.GetProperty("problems").EnumerateArray().Single().GetProperty("message").GetString();
        message.Should().Contain("'main.Prodcut'").And.NotContain("'main.Product'");
    }

    [Theory]
    [InlineData(":root { policy-default: deny }")]
    [InlineData("* { policy-default: deny }")]
    [InlineData("main.prod* { chat-connector: explore }")]
    [InlineData("*.*|has(unit_cost) { chat-connector: explore }")]
    [InlineData("main.PRODUCT.Unit_Cost { visibility: hidden }")]
    public async Task Validate_passes_selectors_the_runtime_matches(string rule)
    {
        var result = await Call("metadata-validate", Profile("sales", rule));

        result.GetProperty("problems").EnumerateArray().Select(p => p.GetProperty("message").GetString())
            .Should().BeEmpty();
    }

    [Fact]
    public async Task Save_refuses_a_rule_on_a_missing_table()
    {
        var act = () => Call("metadata-profile-save", Profile("sales", "main.no_such_table { tenant-filter: tenant_id }"));

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("main.no_such_table");
        File.Exists(ProfileActivation.UserProfilePath(_state, _state.Active!)).Should().BeFalse();
    }

    // Seen in the bug hunt: two profiles could carry one label, and the profile picker lists them
    // by label, so they could not be told apart there.
    [Theory]
    [InlineData("Sales assistant")]
    [InlineData("  sales ASSISTANT ")]
    public async Task A_label_another_profile_shows_is_refused(string label)
    {
        await Call("metadata-profile-save", Profile("sales", Expose));

        var result = await Call("metadata-validate", new { profile = new { name = "support", label, metadata = new[] { Expose } } });

        var problem = result.GetProperty("problems").EnumerateArray().Single();
        problem.GetProperty("ruleIndex").ValueKind.Should().Be(JsonValueKind.Null);
        problem.GetProperty("message").GetString().Should().Contain("already lists a profile as 'Sales assistant' (profile 'sales')");
        var save = () => Call("metadata-profile-save", new { profile = new { name = "support", label, metadata = new[] { Expose } } });
        await save.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_label_is_checked_against_names_and_the_raw_database_but_not_its_own_saved_copy()
    {
        await Call("metadata-profile-save", new { profile = new { name = "sales", metadata = new[] { Expose } } });

        (await Call("metadata-validate", new { profile = new { name = "support", label = "SALES", metadata = new[] { Expose } } }))
            .GetProperty("ok").GetBoolean().Should().BeFalse("an unlabelled profile is listed by its name");
        (await Call("metadata-validate", new { profile = new { name = "support", label = "Database (raw)", metadata = new[] { Expose } } }))
            .GetProperty("ok").GetBoolean().Should().BeFalse();
        (await Call("metadata-validate", new { profile = new { name = "sales", label = "sales", metadata = new[] { Expose } } }))
            .GetProperty("ok").GetBoolean().Should().BeTrue("a profile's own saved copy is not another profile");
        (await Call("metadata-validate", new { profile = new { name = "support", label = "Support desk", metadata = new[] { Expose } } }))
            .GetProperty("ok").GetBoolean().Should().BeTrue();
    }

    [Theory]
    [InlineData("default")]
    [InlineData(".system")]
    [InlineData("has space")]
    public async Task A_name_the_shell_cannot_carry_is_refused(string name)
    {
        var result = await Call("metadata-validate", Profile(name, Expose));

        var problem = result.GetProperty("problems").EnumerateArray().Single();
        problem.GetProperty("ruleIndex").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Save_writes_the_bundled_format_that_the_bundled_reader_loads()
    {
        await Call("metadata-profile-save", Profile("sales", Expose, HideCost));

        var path = ProfileActivation.UserProfilePath(_state, _state.Active!);
        path.Should().StartWith(Path.Combine(_dir, ProfileActivation.ProfilesFolder));
        path.Should().EndWith(".bifrost.json");
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var saved = doc.RootElement.GetProperty("profiles").EnumerateArray().Single();
        saved.GetProperty("name").GetString().Should().Be("sales");
        saved.GetProperty("label").GetString().Should().Be("Sales assistant");
        saved.GetProperty("metadata").EnumerateArray().Select(e => e.GetString()).Should().Equal(Expose, HideCost);

        var get = await Call("metadata-profile-get", new { });
        get.GetProperty("source").GetString().Should().Be("user");
        get.GetProperty("profiles").EnumerateArray().Single().GetProperty("metadata").GetArrayLength().Should().Be(2);
        get.GetProperty("tables").EnumerateArray().Single().GetProperty("columns").EnumerateArray()
            .Select(c => c.GetProperty("name").GetString()).Should().Equal("id", "name", "unit_cost");
    }

    [Fact]
    public async Task Save_refuses_a_profile_that_does_not_validate_and_leaves_the_file_alone()
    {
        await Call("metadata-profile-save", Profile("sales", Expose));
        var path = ProfileActivation.UserProfilePath(_state, _state.Active!);
        var before = await File.ReadAllBytesAsync(path);

        var act = () => Call("metadata-profile-save", Profile("sales", Expose, "main.Product.unit_cost { visibilty: hidden }"));

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("visibilty");
        (await File.ReadAllBytesAsync(path)).Should().Equal(before);
    }

    [Fact]
    public async Task A_crash_between_the_temp_file_and_the_rename_leaves_the_last_saved_file_whole()
    {
        await Call("metadata-profile-save", Profile("sales", Expose));
        var path = ProfileActivation.UserProfilePath(_state, _state.Active!);
        var before = await File.ReadAllBytesAsync(path);

        var crash = () => ProfileActivation.WriteAtomicallyAsync(
            path, Encoding.UTF8.GetBytes("{\"profiles\":[{\"name\":\"torn\""),
            beforeRename: () => throw new IOException("power cut"), CancellationToken.None);

        await crash.Should().ThrowAsync<IOException>();
        (await File.ReadAllBytesAsync(path)).Should().Equal(before);
        Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp").Should().ContainSingle("the new content went to a temp file first");
        (await ProfileActivation.LoadUserAsync(_state, _state.Active!)).Single().Name.Should().Be("sales");
    }

    [Fact]
    public void The_fingerprint_has_no_credential_in_it_and_does_not_change_with_one()
    {
        const string secret = "Hunter2-c6-secret";
        var withPassword = new ActiveConnection($"Server=db1.example;Port=5432;Database=sales;User Id=sa;Password={secret}", BifrostDbProvider.PostgreSql);
        var otherLogin = new ActiveConnection("Server=db1.example;Port=5432;Database=sales;User Id=analyst;Password=different", BifrostDbProvider.PostgreSql);
        var otherDatabase = new ActiveConnection($"Server=db1.example;Port=5432;Database=hr;User Id=sa;Password={secret}", BifrostDbProvider.PostgreSql);

        var fingerprint = ProfileActivation.Fingerprint(withPassword);

        fingerprint.Should().MatchRegex("^[0-9a-f]{32}$");
        fingerprint.Should().Be(ProfileActivation.Fingerprint(otherLogin), "the login and password do not name the database");
        fingerprint.Should().NotBe(ProfileActivation.Fingerprint(otherDatabase));
        ProfileActivation.UserProfilePath(_state, withPassword).Should().NotContain(secret).And.NotContainEquivalentOf("password");
    }

    [Fact]
    public async Task Apply_rebinds_the_profile_so_the_next_tools_preview_drops_a_newly_hidden_column()
    {
        await Call("metadata-profile-save", Profile("sales", Expose));
        await Call("metadata-apply", new { profileName = "sales" });
        AggregateGroupByColumns(await Call("assistant-tools-preview", new { profileName = "sales" }))
            .Should().Equal("id", "name", "unit_cost");

        await Call("metadata-profile-save", Profile("sales", Expose, HideCost));
        // Saved but not applied: the applied profile still shows the column.
        AggregateGroupByColumns(await Call("assistant-tools-preview", new { profileName = "sales" }))
            .Should().Contain("unit_cost");
        await Call("metadata-apply", new { profileName = "sales" });

        AggregateGroupByColumns(await Call("assistant-tools-preview", new { profileName = "sales" }))
            .Should().Equal("id", "name");
        _app.Services.GetRequiredService<BifrostProfileRegistry>().Get("sales")!.Metadata.Should().Equal(Expose, HideCost);
    }

    // A-25: a request that resolved the profile before an Apply installed the old profile's model
    // after the Apply's reset, so every request after it was served the replaced rules.
    [Fact]
    public async Task A_request_in_flight_during_Apply_cannot_leave_the_old_rules_behind()
    {
        await Call("metadata-profile-save", Profile("sales", Expose));
        await Call("metadata-apply", new { profileName = "sales" });
        var cache = (await ProfileActivation.ProfileModelsAsync(_app.Services))!;

        // A tools preview resolves "sales" (without HideCost) and is parked before it reads the memo.
        using var resolved = new SemaphoreSlim(0, 1);
        using var release = new SemaphoreSlim(0, 1);
        var parked = 0;
        cache.OnResolved = name =>
        {
            if (name != "sales" || Interlocked.Exchange(ref parked, 1) == 1)
                return;
            resolved.Release();
            release.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        };
        var inFlight = Task.Run(() => Call("assistant-tools-preview", new { profileName = "sales" }));
        (await resolved.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();

        // The author saves the hidden column and applies, through the pane's own kinds.
        await Call("metadata-profile-save", Profile("sales", Expose, HideCost));
        await Call("metadata-apply", new { profileName = "sales" });
        release.Release();
        await inFlight.WaitAsync(TimeSpan.FromSeconds(30));

        AggregateGroupByColumns(await Call("assistant-tools-preview", new { profileName = "sales" }))
            .Should().Equal(new[] { "id", "name" }, "the request after the Apply reads the applied rules");
    }

    [Fact]
    public async Task A_draft_previews_without_being_saved_or_applied()
    {
        var preview = await Call("assistant-tools-preview", Profile("draft", Expose, HideCost));

        AggregateGroupByColumns(preview).Should().Equal("id", "name");
        preview.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString())
            .Should().Contain("explore_product");
        _app.Services.GetRequiredService<BifrostProfileRegistry>().Get("draft").Should().BeNull();
    }

    [Fact]
    public async Task Apply_and_preview_refuse_a_profile_that_was_never_saved_or_applied()
    {
        var apply = () => Call("metadata-apply", new { profileName = "ghost" });
        var preview = () => Call("assistant-tools-preview", new { profileName = "ghost" });

        await apply.Should().ThrowAsync<ArgumentException>();
        // Not the raw default's (empty) tool list passed off as the profile's.
        await preview.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_reconnect_binds_the_saved_profiles_of_that_database()
    {
        await Call("metadata-profile-save", Profile("sales", Expose, HideCost));
        var registry = _app.Services.GetRequiredService<BifrostProfileRegistry>();
        registry.Get("sales").Should().BeNull("a save alone does not apply");

        await _state.ActivateAsync(_app.Services, new ActiveConnection(_connectionString, BifrostDbProvider.Sqlite), profileSchema: null, CancellationToken.None);

        registry.Get("sales")!.Metadata.Should().Equal(Expose, HideCost);
    }

    // H-53: a table made in the SQL pane stayed out of the schema until a reconnect; the schema is
    // read once per connect and nothing read it again.
    [Fact]
    public async Task Schema_reload_reads_a_table_made_since_the_connect()
    {
        (await Call("metadata-profile-get", new { })).GetProperty("tables").GetArrayLength().Should().Be(1);
        await using (var conn = new SqliteConnection(_connectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE Supplier (id INTEGER PRIMARY KEY, name TEXT NOT NULL)";
            await cmd.ExecuteNonQueryAsync();
        }
        (await Call("metadata-profile-get", new { })).GetProperty("tables").GetArrayLength()
            .Should().Be(1, "the control: without a reload the cached schema is served");

        var reloaded = await Call("schema-reload", new { });

        reloaded.GetProperty("tables").GetInt32().Should().Be(2);
        (await Call("metadata-profile-get", new { })).GetProperty("tables").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()).Should().Equal("Product", "Supplier");
        // A rule on the new table now validates: it matched nothing before the reload.
        (await Call("metadata-validate", Profile("sales", "main.Supplier { chat-connector: explore }")))
            .GetProperty("ok").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Schema_reload_rebinds_a_profile_file_saved_since_the_connect()
    {
        await Call("metadata-profile-save", Profile("sales", Expose));
        var registry = _app.Services.GetRequiredService<BifrostProfileRegistry>();
        registry.Get("sales").Should().BeNull("a save alone does not apply");

        await Call("schema-reload", new { });

        registry.Get("sales").Should().NotBeNull();
    }

    [Fact]
    public async Task The_http_bridge_serves_the_kinds_behind_its_header()
    {
        HttpBridgeEndpoint.Map(_app, _state);
        await _app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
            using var refused = await client.PostAsync("/_bridge/metadata-validate", JsonContent.Create(Profile("sales", Expose)));
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            using var request = new HttpRequestMessage(HttpMethod.Post, "/_bridge/metadata-validate")
            {
                Content = JsonContent.Create(Profile("sales", "main.Product.unit_cost { visibilty: hidden }")),
            };
            request.Headers.Add(HttpBridgeEndpoint.BridgeHeaderName, HttpBridgeEndpoint.BridgeHeaderValue);
            using var response = await client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            body.GetProperty("result").GetProperty("problems").EnumerateArray().Single()
                .GetProperty("ruleIndex").GetInt32().Should().Be(0);
        }
        finally
        {
            await _app.StopAsync();
        }
    }
}
