using System.Data.Common;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.Tool.Commands;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Integration.Test.Cli;

/// <summary>
/// <c>bifrost test</c> and <c>bifrost doctor</c> opened every connection string with the SQL Server
/// driver, so they refused the connection strings <c>serve</c> takes for the other engines.
/// </summary>
public sealed class DiagnosticsEveryEngineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bifrost-diag-{Guid.NewGuid():N}");

    public DiagnosticsEveryEngineTests()
    {
        Directory.CreateDirectory(_dir);
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData(TestEngine.SqlServer)]
    [InlineData(TestEngine.Postgres)]
    [InlineData(TestEngine.MySql)]
    public async Task Test_and_doctor_read_the_database(TestEngine engine)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        await using var db = await TestDatabases.CreateAsync(engine, "diagnostics");
        await AssertDiagnosesAsync(db.ConnectionString, db.CreateConnection);
    }

    [Fact]
    public async Task Test_and_doctor_read_a_sqlite_database()
    {
        var connectionString = $"Data Source={Path.Combine(_dir, "diag.db")};Pooling=False";
        await AssertDiagnosesAsync(connectionString, () => new SqliteConnection(connectionString));
    }

    private async Task AssertDiagnosesAsync(string connectionString, Func<DbConnection> connect)
    {
        await using (var connection = connect())
        {
            await connection.OpenAsync();
            foreach (var sql in new[] { "CREATE TABLE items (id INT PRIMARY KEY, name VARCHAR(20) NULL)", "CREATE VIEW item_ids AS SELECT id FROM items" })
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync();
            }
        }
        var configPath = Path.Combine(_dir, "bifrostql.json");
        await File.WriteAllTextAsync(configPath, """{ "BifrostQL": { "Path": "/gql" } }""");

        var (testExit, test) = await RunAsync(new TestCommand(), "test", "--config", configPath, "--connection-string", connectionString);
        var (doctorExit, doctor) = await RunAsync(new DoctorCommand(), "doctor", "--config", configPath, "--connection-string", connectionString);

        testExit.Should().Be(0, test);
        var summary = JsonDocument.Parse(test).RootElement;
        summary.GetProperty("tableCount").GetInt32().Should().Be(1);
        summary.GetProperty("columnCount").GetInt32().Should().Be(2);
        doctorExit.Should().Be(0, doctor);
        doctor.Should().Contain("1 tables found");
    }

    private static async Task<(int Exit, string Text)> RunAsync(ICommand command, params string[] args)
    {
        var writer = new StringWriter();
        var config = ToolConfig.Parse(args.Append("--json").ToArray());
        var exit = await command.ExecuteAsync(config, new OutputFormatter(writer, true, supportsAnsi: false));
        return (exit, writer.ToString());
    }
}
