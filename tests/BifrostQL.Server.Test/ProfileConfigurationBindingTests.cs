using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// <c>BifrostQL:Profiles</c> in configuration carries every profile setting <c>AddProfile</c>
/// takes. The binder read only <c>modules</c> and <c>requireRole</c>, so a profile's
/// <c>metadata</c> overlay set in appsettings was silently dropped and the profile served the base
/// schema; and any misspelled key (<c>requireRol</c>) was ignored, leaving the profile ungated.
/// </summary>
public sealed class ProfileConfigurationBindingTests : IAsyncLifetime
{
    private const string Profile = "curated";
    private string _dbPath = null!;
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        _dbPath = Path.Combine(Path.GetTempPath(), $"profile-binding-{Guid.NewGuid():N}.db");
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "CREATE TABLE public_items (id INTEGER PRIMARY KEY, name TEXT NOT NULL);" +
            "CREATE TABLE secret_items (id INTEGER PRIMARY KEY, name TEXT NOT NULL);";
        await cmd.ExecuteNonQueryAsync();
    }

    public ValueTask DisposeAsync()
    {
        _host?.Dispose();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task ConfiguredProfileMetadata_ShapesThatProfilesSchema_AndOnlyThatProfile()
    {
        await StartAsync(new Dictionary<string, string?>
        {
            [$"Profiles:{Profile}:label"] = "Curated",
            [$"Profiles:{Profile}:metadata:0"] = "main.secret_items { visibility: hidden }",
        });

        var baseFields = await RootFieldsAsync(profile: null);
        var profileFields = await RootFieldsAsync(Profile);

        baseFields.Should().Contain("secret_items", "control: the base schema publishes the table");
        profileFields.Should().Contain("public_items", "control: the profile's schema was served");
        profileFields.Should().NotContain("secret_items",
            "the profile's configured metadata hides the table in that profile's schema");
    }

    [Theory]
    [InlineData("requireRol")]
    [InlineData("module")]
    public void UnknownProfileSetting_RefusesStartup(string misspelled)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Profiles:{Profile}:{misspelled}"] = "admin",
        }).Build();

        var bind = () => new BifrostSetupOptions().BindProfiles(config.GetSection("Profiles"));
        var bindMulti = () => new BifrostMultiDbOptions().BindProfiles(config.GetSection("Profiles"));

        bind.Should().Throw<InvalidOperationException>().WithMessage($"*'{misspelled}'*");
        bindMulti.Should().Throw<InvalidOperationException>().WithMessage($"*'{misspelled}'*");
    }

    [Fact]
    public void KnownProfileSettings_Bind()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Profiles:{Profile}:modules:0"] = "my-module",
            [$"Profiles:{Profile}:requireRole"] = "admin",
            [$"Profiles:{Profile}:label"] = "Curated",
            [$"Profiles:{Profile}:metadata:0"] = "main.secret_items { visibility: hidden }",
        }).Build();

        var bind = () => new BifrostSetupOptions().BindProfiles(config.GetSection("Profiles"));

        bind.Should().NotThrow("control: the four documented settings are accepted");
    }

    [Fact]
    public void EmptyModulesArray_BindsToNoModules_NotAllModules()
    {
        // "modules": [] in appsettings.json: the JSON provider stores it as a null value, which
        // Get<string[]>() reads as null, and a null Modules list turns every module on.
        var json = $$"""{ "Profiles": { "{{Profile}}": { "modules": [], "label": "Locked" }, "open": { "label": "Open" } } }""";
        var config = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
            .Build();

        var profiles = ProfileConfigurationBinder.Read(config.GetSection("Profiles")).ToDictionary(p => p.Name);

        profiles[Profile].Modules.Should().NotBeNull().And.BeEmpty();
        profiles["open"].Modules.Should().BeNull("control: a profile that omits modules keeps every module on");
    }

    [Fact]
    public async Task UnknownModuleName_IsNamedInAStartupWarning()
    {
        var log = new FakeLogCollector();
        await StartAsync(new Dictionary<string, string?>
        {
            [$"Profiles:{Profile}:modules:0"] = "Soft-Delete",
            [$"Profiles:{Profile}:modules:1"] = "soft-delte",
            [$"Profiles:fine:modules:0"] = "tenant-filter",
            [$"Profiles:open:label"] = "every module",
        }, log);

        var warning = log.GetSnapshot().Where(r => r.Message.Contains("module", StringComparison.OrdinalIgnoreCase)
            && r.Level == LogLevel.Warning).Should().ContainSingle("only one profile names an unknown module").Which.Message;
        warning.Should().Contain($"'{Profile}'").And.Contain("'soft-delte'");
        warning.Should().NotContain("'Soft-Delete'", "module names are matched without regard to case");
    }

    private async Task StartAsync(Dictionary<string, string?> profileSettings, FakeLogCollector? log = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
        };
        foreach (var (k, v) in profileSettings)
            settings[k] = v;
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                if (log is not null)
                    services.AddSingleton<ILoggerFactory>(new LoggerFactory(new[] { new FakeLoggerProvider(log) }));
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString($"Data Source={_dbPath}")
                    .BindProvider("sqlite")
                    .BindProfiles(config.GetSection("Profiles")));
            });
            web.Configure(app => app.UseBifrostQL());
        }).StartAsync();
    }

    private async Task<IReadOnlyList<string>> RootFieldsAsync(string? profile)
    {
        var body = JsonSerializer.Serialize(new { query = "{ __type(name: \"database\") { fields { name } } }" });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (profile is not null)
            request.Headers.Add("X-BifrostQL-Profile", profile);
        using var response = await _host!.GetTestClient().SendAsync(request);
        using var reply = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        reply.RootElement.TryGetProperty("errors", out var errors).Should().BeFalse(
            reply.RootElement.ToString());
        return reply.RootElement.GetProperty("data").GetProperty("__type").GetProperty("fields")
            .EnumerateArray().Select(f => f.GetProperty("name").GetString()!).ToList();
    }
}
