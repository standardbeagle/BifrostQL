using System.Data.Common;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A-14: a MySQL <c>VARCHAR(10)</c> Course Code refused <c>TooLong🌻🌻🌻</c>, ten characters the
/// column stores, because validation counted its thirteen UTF-16 code units. Each engine's length
/// unit is published as <c>_dbSchema</c>'s <c>lengthUnit</c> and validation counts in it. Every
/// fact checks the engine itself as the oracle: what validation refuses, the column cannot hold,
/// and what it accepts, the column stores.
/// </summary>
public sealed class TextLengthUnitTests
{
    // Ten code points, thirteen UTF-16 code units, nineteen UTF-8 bytes.
    private const string TenCharacters = "TooLong🌻🌻🌻";
    private const string TooLongMessage = "code must be at most 10 characters.";

    [SkippableFact]
    public async Task MySql_varchar_counts_characters()
    {
        await using var engine = await Engine.StartAsync(TestEngine.MySql,
            "CREATE TABLE course (id INT PRIMARY KEY, code VARCHAR(10) CHARACTER SET utf8mb4 NULL)");

        (await engine.LengthUnitAsync("code")).Should().Be("codePoints");
        (await engine.InsertAsync(1, TenCharacters)).Should().BeNull("MySQL's VARCHAR(10) holds ten characters");
        (await engine.ScalarAsync("SELECT CHAR_LENGTH(code) FROM course WHERE id = 1")).Should().Be(10);
        (await engine.InsertAsync(2, TenCharacters + "!")).Should().Be(TooLongMessage);
        await engine.OracleRefusesAsync("INSERT INTO course (id, code) VALUES (3, @v)", TenCharacters + "!");
    }

    [SkippableFact]
    public async Task Postgres_varchar_counts_characters()
    {
        await using var engine = await Engine.StartAsync(TestEngine.Postgres,
            "CREATE TABLE course (id INT PRIMARY KEY, code VARCHAR(10) NULL)");

        (await engine.LengthUnitAsync("code")).Should().Be("codePoints");
        (await engine.InsertAsync(1, TenCharacters)).Should().BeNull("PostgreSQL's varchar(10) holds ten characters");
        (await engine.ScalarAsync("SELECT char_length(code) FROM course WHERE id = 1")).Should().Be(10);
        (await engine.InsertAsync(2, TenCharacters + "!")).Should().Be(TooLongMessage);
        await engine.OracleRefusesAsync("INSERT INTO course (id, code) VALUES (3, @v)", TenCharacters + "!");
    }

    [SkippableFact]
    public async Task SqlServer_nvarchar_counts_utf16_code_units()
    {
        await using var engine = await Engine.StartAsync(TestEngine.SqlServer,
            "CREATE TABLE course (id INT PRIMARY KEY, code NVARCHAR(10) NULL)");

        (await engine.LengthUnitAsync("code")).Should().Be("utf16CodeUnits");
        // nvarchar(10) is ten byte-pairs: the three sunflowers take six.
        await engine.OracleRefusesAsync("INSERT INTO course (id, code) VALUES (9, @v)", TenCharacters);
        (await engine.InsertAsync(1, TenCharacters)).Should().Be(TooLongMessage);
        (await engine.InsertAsync(2, "TooLong🌻")).Should().BeNull("nine UTF-16 units fit");
        (await engine.ScalarAsync("SELECT DATALENGTH(code) FROM course WHERE id = 2")).Should().Be(18);
    }

    [SkippableFact]
    public async Task SqlServer_varchar_on_a_single_byte_code_page_counts_utf16_code_units()
    {
        await using var engine = await Engine.StartAsync(TestEngine.SqlServer,
            "CREATE TABLE course (id INT PRIMARY KEY, code VARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NULL)");

        (await engine.LengthUnitAsync("code")).Should().Be("utf16CodeUnits");
        // A character outside the code page becomes one '?' per UTF-16 unit.
        await engine.OracleRefusesAsync("INSERT INTO course (id, code) VALUES (9, @v)", "TooLong🌻🌻");
        (await engine.InsertAsync(1, "TooLong🌻🌻")).Should().Be(TooLongMessage);
        (await engine.InsertAsync(2, "TooLong🌻")).Should().BeNull();
        (await engine.ScalarAsync("SELECT DATALENGTH(code) FROM course WHERE id = 2")).Should().Be(9);
    }

    [SkippableFact]
    public async Task SqlServer_varchar_under_a_utf8_collation_counts_utf8_bytes()
    {
        await using var engine = await Engine.StartAsync(TestEngine.SqlServer,
            "CREATE TABLE course (id INT PRIMARY KEY, code VARCHAR(10) COLLATE Latin1_General_100_CI_AS_SC_UTF8 NULL)");

        (await engine.LengthUnitAsync("code")).Should().Be("utf8Bytes");
        // Nine characters, twelve bytes (é two, € three).
        await engine.OracleRefusesAsync("INSERT INTO course (id, code) VALUES (9, @v)", "TooLongé€");
        (await engine.InsertAsync(1, "TooLongé€")).Should().Be(TooLongMessage);
        (await engine.InsertAsync(2, "Tooé€")).Should().BeNull("eight bytes fit");
        (await engine.ScalarAsync("SELECT DATALENGTH(code) FROM course WHERE id = 2")).Should().Be(8);
    }

    private sealed class Engine : IAsyncDisposable
    {
        private readonly TestDatabase _db;
        private readonly IHost _host;
        private readonly HttpClient _client;

        private Engine(TestDatabase db, IHost host)
        {
            _db = db;
            _host = host;
            _client = host.GetTestClient();
        }

        public static async Task<Engine> StartAsync(TestEngine kind, string ddl)
        {
            Skip.IfNot(TestDatabases.IsConfigured(kind), TestDatabases.NotConfiguredReason(kind));
            var db = await TestDatabases.CreateAsync(kind, "text length unit");
            await db.ExecuteAsync(ddl);
            var provider = kind switch
            {
                TestEngine.SqlServer => "sqlserver",
                TestEngine.Postgres => "postgres",
                _ => "mysql",
            };
            switch (kind)
            {
                case TestEngine.SqlServer:
                    DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
                    break;
                case TestEngine.Postgres:
                    DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
                    break;
                default:
                    DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
                    break;
            }
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bifrost:DisableAuth"] = "true",
                ["Bifrost:Path"] = "/graphql",
            }).Build();
            var host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddBifrostQL(o => o
                        .BindConfiguration(config.GetSection("Bifrost"))
                        .BindConnectionString(db.ConnectionString)
                        .BindProvider(provider));
                });
                web.Configure(app => app.UseBifrostQL());
            }).StartAsync();
            return new Engine(db, host);
        }

        public async Task<string?> LengthUnitAsync(string column)
        {
            using var reply = await PostAsync("""{ _dbSchema(graphQlName: "course") { columns { graphQlName maxLength lengthUnit } } }""", null);
            reply.RootElement.TryGetProperty("errors", out _).Should().BeFalse(reply.RootElement.GetRawText());
            var entry = reply.RootElement.GetProperty("data").GetProperty("_dbSchema")[0].GetProperty("columns")
                .EnumerateArray().Single(c => c.GetProperty("graphQlName").GetString() == column);
            entry.GetProperty("maxLength").GetInt32().Should().Be(10);
            return entry.GetProperty("lengthUnit").GetString();
        }

        /// <summary>The insert's first error message, or null when it committed.</summary>
        public async Task<string?> InsertAsync(int id, string code)
        {
            using var reply = await PostAsync("mutation($id: Int!, $code: String) { course(insert: { id: $id, code: $code }) }", new { id, code });
            if (reply.RootElement.TryGetProperty("errors", out var errors))
                return errors[0].GetProperty("message").GetString();
            return null;
        }

        public async Task<long> ScalarAsync(string sql)
        {
            await using var connection = _db.CreateConnection();
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        /// <summary>The engine itself refuses <paramref name="value"/> through a direct parameterized insert.</summary>
        public async Task OracleRefusesAsync(string sql, string value)
        {
            await using var connection = _db.CreateConnection();
            await connection.OpenAsync();
            if (_db.Engine == TestEngine.MySql)
            {
                await using var strict = connection.CreateCommand();
                strict.CommandText = "SET SESSION sql_mode = 'STRICT_ALL_TABLES'";
                await strict.ExecuteNonQueryAsync();
            }
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@v";
            parameter.Value = value;
            command.Parameters.Add(parameter);
            var act = async () => await command.ExecuteNonQueryAsync();
            await act.Should().ThrowAsync<DbException>($"the column cannot hold '{value}'");
        }

        private async Task<JsonDocument> PostAsync(string query, object? variables)
        {
            using var content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json");
            using var response = await _client.PostAsync("/graphql", content);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _host.StopAsync();
            _host.Dispose();
            await _db.DisposeAsync();
        }
    }
}
