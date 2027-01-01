using BifrostQL.Core.Model;
using BifrostQL.Sqlite;
using BifrostQL.Tool.Commands;
using FluentAssertions;

namespace BifrostQL.Integration.Test.Cli;

/// <summary>
/// SQLite's driver creates the file it is asked to open, so a command that only reads reported
/// success on a mistyped path and left an empty database there.
/// </summary>
public sealed class SqliteMissingFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bifrost-missing-{Guid.NewGuid():N}");
    private readonly string _config;

    public SqliteMissingFileTests()
    {
        Directory.CreateDirectory(_dir);
        _config = Path.Combine(_dir, "bifrostql.json");
        File.WriteAllText(_config, """{ "BifrostQL": { "Path": "/gql" } }""");
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData("test")]
    [InlineData("doctor")]
    [InlineData("watch")]
    [InlineData("schema")]
    [InlineData("export")]
    [InlineData("config-generate")]
    [InlineData("config-validate")]
    public async Task A_command_fails_on_a_missing_file_and_creates_none(string name)
    {
        var path = Path.Combine(_dir, "mistyped.db");
        ICommand command = name switch
        {
            "test" => new TestCommand(),
            "doctor" => new DoctorCommand(),
            "watch" => new WatchCommand(),
            "schema" => new SchemaCommand(),
            "export" => new ExportCommand(),
            "config-generate" => new ConfigGenerateCommand(),
            _ => new ConfigValidateCommand(),
        };

        var (exit, text) = await RunAsync(command, name, $"Data Source={path};Password=hunter2secret");

        File.Exists(path).Should().BeFalse(text);
        exit.Should().Be(1, text);
        text.Should().Contain("database file does not exist").And.NotContain("hunter2secret");
    }

    [Theory]
    [InlineData("Data Source={0}")]
    [InlineData("Data Source=file:{0}")]
    [InlineData("Data Source={0};Mode=ReadWrite")]
    [InlineData("Data Source=file:{0}?mode=ro")]
    [InlineData("Data Source=file:{0}-without-an-extension")]
    public async Task Serve_refuses_a_missing_file(string format)
    {
        var path = Path.Combine(_dir, "mistyped.db");
        var writer = new StringWriter();
        var config = ToolConfig.Parse(new[] { "serve", "--config", _config, "--connection-string", string.Format(format, path), "--json" });

        var resolved = await ServeCommand.ResolveConnectionString(config, new OutputFormatter(writer, true, supportsAnsi: false));

        resolved.Should().BeNull();
        writer.ToString().Should().Contain("database file does not exist");
        File.Exists(path).Should().BeFalse();
    }

    [Theory]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=shared;Mode=Memory;Cache=Shared")]
    [InlineData("Data Source=file::memory:?cache=shared")]
    [InlineData("Data Source=file:shop?mode=memory&cache=shared")]
    public async Task An_in_memory_database_is_still_read(string connectionString)
    {
        var (exit, text) = await RunAsync(new TestCommand(), "test", connectionString);

        exit.Should().Be(0, text);
    }

    [Fact]
    public async Task A_file_removed_while_watching_is_not_created_again()
    {
        var path = Path.Combine(_dir, "removed.db");

        var read = () => WatchCommand.GetSchemaHashAsync($"Data Source={path}");

        await read.Should().ThrowAsync<FileNotFoundException>();
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task A_string_that_asks_for_creation_still_creates()
    {
        var path = Path.Combine(_dir, "asked.db");

        var (exit, text) = await RunAsync(new TestCommand(), "test", $"Data Source={path};Mode=ReadWriteCreate;Pooling=False");

        exit.Should().Be(0, text);
        File.Exists(path).Should().BeTrue();
    }

    private async Task<(int Exit, string Text)> RunAsync(ICommand command, string name, string connectionString)
    {
        var writer = new StringWriter();
        var config = ToolConfig.Parse(new[] { name, "--config", _config, "--connection-string", connectionString, "--json" });
        // watch polls until it is interrupted, so one that does not refuse never returns.
        var exit = await command.ExecuteAsync(config, new OutputFormatter(writer, true, supportsAnsi: false))
            .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        return (exit, writer.ToString());
    }
}
