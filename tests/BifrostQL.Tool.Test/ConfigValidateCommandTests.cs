using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Sqlite;
using BifrostQL.Tool.Commands;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Tool.Test;

/// <summary>
/// `bifrost config-validate` parses with the runtime MetadataLoader and, given a connection,
/// loads the model so ModelConfigValidator runs. A config the server would refuse must fail
/// here, and one the server accepts must pass.
/// </summary>
public sealed class ConfigValidateCommandTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bifrost-config-validate-{Guid.NewGuid():N}");

    public ConfigValidateCommandTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task CommaMultiSelectorAndSemicolonInVerbatimValue_AreValid()
    {
        var (exit, json) = await RunAsync(null,
            "dbo.orders, dbo.invoices { soft-delete: deleted_at }",
            "dbo.orders { computed-sql: `a:String:{x}; b:String:{y}` }");

        exit.Should().Be(0, json.ToString());
        json.GetProperty("success").GetBoolean().Should().BeTrue();
        json.GetProperty("errorCount").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task DuplicateKey_IsAnError()
    {
        var (exit, json) = await RunAsync(null, "dbo.orders { soft-delete: deleted_at; soft-delete: removed_at }");

        exit.Should().Be(1);
        Messages(json).Should().ContainSingle().Which.Should().Contain("Duplicate metadata key 'soft-delete'");
    }

    [Fact]
    public async Task MalformedSegment_IsAnError()
    {
        var (exit, json) = await RunAsync(null, "dbo.orders { soft-delete: deleted_at; tenant-filter }");

        exit.Should().Be(1);
        Messages(json).Should().ContainSingle().Which.Should().Contain("Invalid metadata property 'tenant-filter'");
    }

    [Fact]
    public async Task EveryMalformedRule_IsReported()
    {
        var (exit, json) = await RunAsync(null,
            "no braces",
            "dbo.orders { soft-delete: deleted_at }",
            "dbo.orders { tenant-filter }");

        exit.Should().Be(1);
        Messages(json).Should().HaveCount(2);
    }

    [Fact]
    public async Task WithConnection_ModelConfigValidatorRuns()
    {
        var connectionString = await CreateDatabaseAsync();

        var (exit, json) = await RunAsync(connectionString, "main.orders.created_by { populate: created-by }");

        exit.Should().Be(1);
        Messages(json).Should().ContainSingle().Which.Should().Contain("user-audit-key");
    }

    [Fact]
    public async Task WithConnection_AValidModelPasses()
    {
        var connectionString = await CreateDatabaseAsync();

        var (exit, json) = await RunAsync(connectionString,
            ":root { user-audit-key: id }",
            "main.orders.created_by { populate: created-by }");

        exit.Should().Be(0, json.ToString());
        json.GetProperty("modelValidated").GetBoolean().Should().BeTrue();
    }

    // H-52 sibling: a selector that matches no table or column was "valid against the database
    // schema"; the server then dropped the rule without a word.
    [Theory]
    [InlineData("main.ordrs { tenant-filter: title }", "main.ordrs")]
    [InlineData("main.orders.tenant { visibility: hidden }", "main.orders.tenant")]
    public async Task WithConnection_ASelectorThatMatchesNothing_IsAnError(string rule, string selector)
    {
        var connectionString = await CreateDatabaseAsync();

        var (exit, json) = await RunAsync(connectionString, "main.orders.title { visibility: hidden }", rule);

        exit.Should().Be(1, json.ToString());
        Messages(json).Should().ContainSingle().Which.Should().Contain($"Selector '{selector}' matches nothing");
    }

    [Fact]
    public async Task WithConnection_AProfileSelectorThatMatchesNothing_NamesTheProfile()
    {
        var connectionString = await CreateDatabaseAsync();
        var config = JsonSerializer.Serialize(new
        {
            BifrostQL = new
            {
                Profiles = new Dictionary<string, object>
                {
                    ["partner"] = new { metadata = new[] { "main.order { visibility: hidden }" } },
                },
            },
        });

        var (exit, json) = await RunRawAsync(connectionString, config);

        exit.Should().Be(1, json.ToString());
        Messages(json).Should().ContainSingle().Which.Should()
            .StartWith("Profile 'partner': ").And.Contain("Selector 'main.order' matches nothing");
    }

    [Fact]
    public async Task MalformedConfigJson_IsReportedAsJson()
    {
        var (exit, json) = await RunRawAsync(null, "{ \"BifrostQL\": { \"Metadata\": [ ");

        exit.Should().Be(1);
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().StartWith("Config file is not valid JSON:");
    }

    // The server reads appsettings through AddJsonFile, which skips comments and allows trailing
    // commas (samples/HostedSpa/appsettings.json relies on both). The CLI must read the same file.
    private const string CommentedConfig = """
        {
          // connection for the CLI and the server
          "ConnectionStrings": { "bifrost": "Data Source=commented.db", },
          "BifrostQL": {
            /* block comment */
            "Path": "/gql",
            "Metadata": [
              // one rule per line
              "dbo.orders { soft-delete: deleted_at }",
              "dbo.items { tenant-filter }",
            ],
          },
        }
        """;

    [Fact]
    public async Task CommentedConfigWithTrailingCommas_IsReadLikeTheServerReadsIt()
    {
        var (exit, json) = await RunRawAsync(null, CommentedConfig);

        exit.Should().Be(1, "the second rule is malformed");
        json.TryGetProperty("error", out _).Should().BeFalse("the file itself is valid configuration JSON");
        Messages(json).Should().ContainSingle().Which.Should().Contain("Invalid metadata property 'tenant-filter'");
    }

    [Fact]
    public void CommentedConfig_ServeAndDoctorReadersAcceptIt()
    {
        ConfigFileReader.ReadServeConfig(CommentedConfig).ConnectionString.Should().Be("Data Source=commented.db");
        var section = ConfigFileReader.ReadServeConfig(CommentedConfig.Replace("\"dbo.items { tenant-filter }\",", "")).Section;
        section.Path.Should().Be("/gql");
        section.Metadata.Should().Equal("dbo.orders { soft-delete: deleted_at }");
    }

    [Fact]
    public void KeysInAnotherCase_AreReadLikeTheServerReadsThem()
    {
        // The server reads configuration keys case-insensitively. The CLI looked up exact
        // spellings, so these were reported missing or read as defaults.
        const string config = """
            {
              "connectionstrings": { "Bifrost": "Data Source=lower.db" },
              "BIFROSTQL": {
                "PATH": "/gql",
                "playGround": "/pg",
                "disableauth": false,
                "METADATA": [ "dbo.orders { soft-delete: deleted_at }" ]
              }
            }
            """;

        ConfigFileReader.ReadServeConfig(config).ConnectionString.Should().Be("Data Source=lower.db");
        var section = ConfigFileReader.ReadServeConfig(config).Section;
        section.Path.Should().Be("/gql");
        section.Playground.Should().Be("/pg");
        section.DisableAuth.Should().BeFalse();
        section.Metadata.Should().Equal("dbo.orders { soft-delete: deleted_at }");
    }

    [Theory]
    [InlineData("""{ "ConnectionStrings": { "bifrost": "Data Source=a.db", "Bifrost": "Data Source=b.db" } }""")]
    [InlineData("""{ "ConnectionStrings": { "bifrost": "Data Source=a.db" }, "connectionStrings": { "Bifrost": "Data Source=b.db" } }""")]
    public void DuplicateCaseKeys_AreRefusedAsTheServerRefusesThem(string config)
    {
        // The configuration provider refuses keys that differ only in case; the CLI picked one.
        FluentActions.Invoking(() => ConfigFileReader.ReadServeConfig(config))
            .Should().Throw<ConfigFileShapeException>().WithMessage("*duplicate key*")
            .Which.Message.Should().NotContain("a.db").And.NotContain("b.db");
    }

    [Fact]
    public void DuplicateCaseKeysInTheBifrostSection_AreRefused()
    {
        FluentActions.Invoking(() => ConfigFileReader.ReadServeConfig("""{ "BifrostQL": { "Path": "/a", "path": "/b" } }"""))
            .Should().Throw<ConfigFileShapeException>().WithMessage("*duplicate key*");
    }

    [Theory]
    [InlineData("""{ "connectionstrings": 5 }""", "connectionStrings section must be a JSON object, found Number")]
    [InlineData("""{ "ConnectionStrings": { "BIFROST": { "a": "b" } } }""", "connectionStrings.bifrost must be a string, found Object")]
    [InlineData("""{ "ConnectionStrings": { "bifrost": [ "a" ] } }""", "connectionStrings.bifrost must be a string, found Array")]
    [InlineData("""{ "ConnectionStrings": { "other": "x" }, "connectionStrings": { "Bifrost": 5 } }""", "connectionStrings.bifrost must be a string, found Number")]
    public void MisShapedConnectionStrings_AreReportedAsShapeErrors(string config, string expected)
        => FluentActions.Invoking(() => ConfigFileReader.ReadServeConfig(config))
            .Should().Throw<ConfigFileShapeException>().WithMessage($"*{expected}*");

    // Configuration splits a property name on ':', so a colon-keyed property is the same key as
    // the nested form. The shape check matched one JSON segment at a time and missed it, and the
    // configuration then read the number or bool as its text.
    [Theory]
    [InlineData("""{ "ConnectionStrings:bifrost": 42 }""", "connectionStrings.bifrost must be a string, found Number")]
    [InlineData("""{ "connectionstrings:BIFROST": true }""", "connectionStrings.bifrost must be a string, found True")]
    public void ColonKeyedNonStringConnectionString_IsAShapeError(string config, string expected)
        => FluentActions.Invoking(() => ConfigFileReader.ReadServeConfig(config))
            .Should().Throw<ConfigFileShapeException>().WithMessage($"*{expected}*");

    [Theory]
    [InlineData("""{ "BifrostQL:Path": 5 }""", "BifrostQL:Path must be a string, found Number")]
    [InlineData("""{ "bifrostql:PATH": false }""", "BifrostQL:Path must be a string, found False")]
    [InlineData("""{ "BifrostQL": { "Path": 5 } }""", "BifrostQL:Path must be a string, found Number")]
    [InlineData("""{ "BifrostQL:Playground": true }""", "BifrostQL:Playground must be a string, found True")]
    public void NonStringPaths_AreShapeErrors(string config, string expected)
        => FluentActions.Invoking(() => ConfigFileReader.ReadServeConfig(config))
            .Should().Throw<ConfigFileShapeException>().WithMessage($"*{expected}*");

    public static TheoryData<string> ShapesServeRefuses() => new()
    {
        """{ "BifrostQL": { "Path": 5 } }""",
        """{ "BifrostQL:Playground": true }""",
        """{ "BifrostQL": { "DisableAuth": "maybe" } }""",
        """{ "ConnectionStrings": { "bifrost": 42 } }""",
        """{ "ConnectionStrings:bifrost": [ "a" ] }""",
        """{ "connectionStrings": 5 }""",
    };

    // A second public reader would let a command read the file without serve's full check set.
    [Fact]
    public void ConfigFileReader_ExposesOnlyReadServeConfig()
        => typeof(ConfigFileReader)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly)
            .Where(m => !m.IsPrivate)
            .Select(m => m.Name)
            .Should().Equal(nameof(ConfigFileReader.ReadServeConfig));

    private static string ServeRefusal(string config)
        => FluentActions.Invoking(() => ConfigFileReader.ReadServeConfig(config))
            .Should().Throw<ConfigFileShapeException>().Which.Message;

    // config-validate read only the metadata rules, so a file serve refuses at its shape check
    // passed validate. Both seams run in one fact, and validate must refuse with serve's message.
    [Theory]
    [MemberData(nameof(ShapesServeRefuses))]
    public async Task ShapeServeRefuses_IsRefusedByConfigValidate(string config)
    {
        var serveRefusal = ServeRefusal(config);

        var (exit, json) = await RunRawAsync(null, config);

        exit.Should().Be(1, "config-validate must refuse a file serve refuses");
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Be(serveRefusal);
    }

    // doctor read only the connection string and the metadata rules, so "Path": 5 passed doctor
    // and then serve refused it. With --connection-string it skipped the connectionStrings
    // checks too. Doctor must report serve's refusal, once, with and without the flag.
    [Theory]
    [MemberData(nameof(ShapesServeRefuses))]
    public async Task ShapeServeRefuses_IsRefusedByDoctor(string config)
    {
        var serveRefusal = ServeRefusal(config);
        var configPath = Path.Combine(_dir, "bifrostql.json");
        await File.WriteAllTextAsync(configPath, config);

        foreach (var flag in new[] { false, true })
        {
            var json = await RunDoctorAsync(configPath, flag);

            json.GetProperty("success").GetBoolean().Should().BeFalse();
            json.GetProperty("issues").EnumerateArray()
                .Where(i => i.GetProperty("title").GetString() == "Invalid Config File")
                .Select(i => i.GetProperty("message").GetString())
                .Should().Equal(new[] { serveRefusal }, $"--connection-string given: {flag}");
        }
    }

    // Control: a well-shaped file with no connection string is not a config-file fault when the
    // flag supplies the connection, matching serve.
    [Fact]
    public async Task WellShapedFileWithoutConnectionString_DoctorWithFlag_ReportsNoConfigFileIssue()
    {
        var configPath = Path.Combine(_dir, "bifrostql.json");
        await File.WriteAllTextAsync(configPath, """{ "BifrostQL": { "Path": "/gql", "Metadata": [ "dbo.orders { soft-delete: deleted_at }" ] } }""");

        var json = await RunDoctorAsync(configPath, connectionStringFlag: true);

        json.GetProperty("issues").EnumerateArray()
            .Select(i => i.GetProperty("title").GetString())
            .Should().NotContain("Invalid Config File");
        json.GetProperty("checks").EnumerateArray()
            .Should().Contain(c => c.GetProperty("name").GetString() == "Metadata Rules"
                && c.GetProperty("message").GetString() == "1 rules found");
    }

    // A connection string that fails to parse, so doctor never dials a server.
    private static async Task<JsonElement> RunDoctorAsync(string configPath, bool connectionStringFlag)
    {
        var args = new List<string> { "doctor", "--config", configPath, "--json" };
        if (connectionStringFlag)
            args.AddRange(new[] { "--connection-string", "Bogus Keyword=1" });
        var writer = new StringWriter();
        await new DoctorCommand().ExecuteAsync(ToolConfig.Parse(args.ToArray()), new OutputFormatter(writer, jsonMode: true));
        return JsonDocument.Parse(writer.ToString()).RootElement.Clone();
    }

    [Fact]
    public void ColonKeyedStringValues_AreReadLikeTheServerReadsThem()
    {
        const string config = """
            { "ConnectionStrings:bifrost": "Data Source=colon.db", "BifrostQL:Path": "/gql", "bifrostql:playground": "/pg" }
            """;

        ConfigFileReader.ReadServeConfig(config).ConnectionString.Should().Be("Data Source=colon.db");
        var section = ConfigFileReader.ReadServeConfig(config).Section;
        section.Path.Should().Be("/gql");
        section.Playground.Should().Be("/pg");
    }

    [Fact]
    public void NonBooleanDisableAuth_IsAShapeError_ThatDoesNotQuoteTheValue()
        => FluentActions.Invoking(() => ConfigFileReader.ReadServeConfig("""{ "BifrostQL": { "DisableAuth": "maybe-secret" } }"""))
            .Should().Throw<ConfigFileShapeException>().WithMessage("*BifrostQL:DisableAuth*")
            .Which.Message.Should().NotContain("maybe-secret");

    [Fact]
    public async Task NumberMetadataRule_IsReportedAsTheServerReportsIt()
    {
        // Configuration binds a JSON number as its text, so the server reads "42" as a rule and
        // refuses it at parse; config-validate reports the same refusal.
        var (exit, json) = await RunRawAsync(null, "{ \"BifrostQL\": { \"Metadata\": [ 42 ] } }");

        exit.Should().Be(1);
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        Messages(json).Should().ContainSingle().Which.Should().Contain("Invalid metadata rule '42'");
    }

    [Fact]
    public async Task ScalarMetadata_IsReportedAsAShapeError()
    {
        // The server refuses this at startup (BifrostSetupOptions); before, config-validate
        // read no rules from it and called the file valid.
        var (exit, json) = await RunRawAsync(null, "{ \"BifrostQL\": { \"Metadata\": \"dbo.orders { tenant-filter: tenant_id }\" } }");

        exit.Should().Be(1);
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Contain("BifrostQL:Metadata").And.Contain("array of rule strings")
            .And.NotContain("tenant_id");
    }

    [Fact]
    public async Task ObjectEntryInMetadata_IsReportedAsAShapeError()
    {
        var (exit, json) = await RunRawAsync(null,
            "{ \"BifrostQL\": { \"Metadata\": [ \"dbo.orders { soft-delete: deleted_at }\", { \"rule\": \"dbo.items { tenant-filter: tenant_id }\" } ] } }");

        exit.Should().Be(1);
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Contain("BifrostQL:Metadata:1").And.Contain("rule string")
            .And.NotContain("tenant_id");
    }

    [Fact]
    public async Task NonObjectRoot_IsReportedAsAShapeError()
    {
        var (exit, json) = await RunRawAsync(null, "[ \"dbo.orders { soft-delete: deleted_at }\" ]");

        exit.Should().Be(1);
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().NotContain("not valid JSON")
            .And.Contain("root must be a JSON object").And.Contain("Array");
    }

    [Fact]
    public async Task NonObjectBifrostSection_IsReportedAsAShapeError()
    {
        var (exit, json) = await RunRawAsync(null, "{ \"BifrostQL\": 5 }");

        exit.Should().Be(1);
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().NotContain("not valid JSON")
            .And.Contain("BifrostQL section must be a JSON object").And.Contain("Number");
    }

    [Fact]
    public async Task MalformedConnectionString_IsReportedWithoutEchoingIt()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        var connectionString = $"Data Source={Path.Combine(_dir, "model.db")};Password=hunter2-secret;Bogus Keyword=1";

        var (exit, json, text) = await RunWithTextAsync(connectionString, "main.orders { soft-delete: deleted_at }");

        exit.Should().Be(1);
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("modelValidated").GetBoolean().Should().BeFalse();
        Messages(json).Should().ContainSingle().Which.Should().Be(CliErrorText.MalformedConnectionString);
        text.Should().NotContain("hunter2-secret").And.NotContain(_dir);
    }

    [Fact]
    public async Task MissingProviderFactory_IsAnEnvironmentFailure_NotAConfigIssue()
    {
        // No MySQL factory is registered in this test host, so the load fails before any rule is
        // checked: an InvalidOperationException that is not the validator's refusal.
        var (exit, json) = await RunAsync(
            "Server=127.0.0.1;Port=3306;Database=app;Uid=app", "main.orders { soft-delete: deleted_at }");

        exit.Should().Be(1);
        json.TryGetProperty("issues", out _).Should().BeFalse(
            "a missing provider package is not an error in the config file");
        json.TryGetProperty("errorCount", out _).Should().BeFalse();
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Contain("No factory registered",
            "control: the load failed on the provider, not on a rule");
    }

    [Fact]
    public async Task MissingProviderFactory_TextOutputIsAValidationFailure_NotAnErrorCount()
    {
        var configPath = Path.Combine(_dir, "bifrostql.json");
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new { BifrostQL = new { Metadata = new[] { "main.orders { soft-delete: deleted_at }" } } }));

        var writer = new StringWriter();
        var exit = await new ConfigValidateCommand().ExecuteAsync(
            ToolConfig.Parse(new[] { "config-validate", "--config", configPath, "--connection-string", "Server=127.0.0.1;Port=3306;Database=app;Uid=app" }),
            new OutputFormatter(writer, jsonMode: false, supportsAnsi: false));

        exit.Should().Be(1);
        writer.ToString().Should().Contain("Validation failed: No factory registered")
            .And.NotContain("error(s)");
    }

    [Fact]
    public async Task ParseErrors_SayTheModelWasNotValidated()
    {
        var connectionString = await CreateDatabaseAsync();

        var (exit, json) = await RunAsync(connectionString, "main.orders { tenant-filter }");

        exit.Should().Be(1);
        json.GetProperty("modelValidated").GetBoolean().Should().BeFalse();
        json.GetProperty("modelNotValidatedReason").GetString().Should().Contain("model not validated");
    }

    [Fact]
    public async Task ParseErrors_TextOutputSaysTheModelWasNotValidated()
    {
        var connectionString = await CreateDatabaseAsync();
        var configPath = Path.Combine(_dir, "bifrostql.json");
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new { BifrostQL = new { Metadata = new[] { "main.orders { tenant-filter }" } } }));

        var writer = new StringWriter();
        var exit = await new ConfigValidateCommand().ExecuteAsync(
            ToolConfig.Parse(new[] { "config-validate", "--config", configPath, "--connection-string", connectionString }),
            new OutputFormatter(writer, jsonMode: false, supportsAnsi: false));

        exit.Should().Be(1);
        writer.ToString().Should().Contain("model not validated");
    }

    // The server's own widening check runs over BifrostQL:Profiles: a profile overlay that
    // un-hides a base-hidden column is an error naming the profile, the same overlay with
    // allowWidening passes, and a tightening overlay passes.
    [Theory]
    [InlineData("main.orders.title { visibility: visible }", false, true)]
    [InlineData("main.orders.title { visibility: visible }", true, false)]
    [InlineData("main.orders.created_by { visibility: hidden }", false, false)]
    public async Task WithConnection_ProfileOverlay_WideningIsAnError_UnlessAllowed(
        string overlay, bool allowWidening, bool expectError)
    {
        var connectionString = await CreateDatabaseAsync();
        var config = JsonSerializer.Serialize(new
        {
            BifrostQL = new
            {
                Metadata = new[] { "main.orders.title { visibility: hidden }" },
                Profiles = new Dictionary<string, object>
                {
                    ["partner"] = new { metadata = new[] { overlay }, allowWidening },
                },
            },
        });

        var (exit, json) = await RunRawAsync(connectionString, config);

        if (expectError)
        {
            exit.Should().Be(1, json.ToString());
            Messages(json).Should().ContainSingle().Which.Should()
                .Contain("Profile 'partner' metadata widens the base rules")
                .And.Contain("main.orders.title is hidden in the base and published by the profile");
        }
        else
        {
            exit.Should().Be(0, json.ToString());
        }
    }

    [Fact]
    public async Task ProfileWithUnknownSetting_IsRefusedLikeTheHostRefusesIt()
    {
        var config = JsonSerializer.Serialize(new
        {
            BifrostQL = new
            {
                Profiles = new Dictionary<string, object> { ["partner"] = new { allowWidenning = true } },
            },
        });

        var (exit, json) = await RunRawAsync(null, config);

        exit.Should().Be(1);
        Messages(json).Should().ContainSingle().Which.Should().Contain("'allowWidenning'");
    }

    private async Task<string> CreateDatabaseAsync()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        var connectionString = $"Data Source={Path.Combine(_dir, "model.db")}";
        await using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE orders (id INTEGER PRIMARY KEY, title TEXT NOT NULL, created_by TEXT NULL)";
        await cmd.ExecuteNonQueryAsync();
        return connectionString;
    }

    private Task<(int Exit, JsonElement Json)> RunAsync(string? connectionString, params string[] rules)
        => RunRawAsync(connectionString, JsonSerializer.Serialize(new { BifrostQL = new { Metadata = rules } }));

    private async Task<(int Exit, JsonElement Json)> RunRawAsync(string? connectionString, string configJson)
    {
        var (exit, json, _) = await RunConfigAsync(connectionString, configJson);
        return (exit, json);
    }

    private Task<(int Exit, JsonElement Json, string Text)> RunWithTextAsync(string? connectionString, params string[] rules)
        => RunConfigAsync(connectionString, JsonSerializer.Serialize(new { BifrostQL = new { Metadata = rules } }));

    private async Task<(int Exit, JsonElement Json, string Text)> RunConfigAsync(string? connectionString, string configJson)
    {
        var configPath = Path.Combine(_dir, "bifrostql.json");
        await File.WriteAllTextAsync(configPath, configJson);

        var args = new List<string> { "config-validate", "--config", configPath, "--json" };
        if (connectionString != null)
            args.AddRange(new[] { "--connection-string", connectionString });

        var writer = new StringWriter();
        var exit = await new ConfigValidateCommand().ExecuteAsync(ToolConfig.Parse(args.ToArray()), new OutputFormatter(writer, jsonMode: true));
        var text = writer.ToString();
        return (exit, JsonDocument.Parse(text).RootElement.Clone(), text);
    }

    private static IReadOnlyList<string> Messages(JsonElement json)
        => json.TryGetProperty("issues", out var issues)
            ? issues.EnumerateArray().Select(i => i.GetProperty("message").GetString()!).ToList()
            : new[] { json.GetProperty("error").GetString()! };
}
